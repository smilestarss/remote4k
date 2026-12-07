import http from 'node:http';
import { createHash, randomBytes, randomInt, timingSafeEqual } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';

const token = () => randomBytes(32).toString('hex');
const hash = value => createHash('sha256').update(value).digest('hex');
const hex = value => typeof value === 'string' && /^[a-f0-9]{64}$/.test(value);
const now = () => Date.now();
const minute = 60_000;
const label = value => String(value ?? '').replace(/[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]/g, '').trim().slice(0, 48);
const ip = value => {
  if (typeof value !== 'string' || !/^100\.\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(value)) return false;
  const [, b, c, d] = value.split('.').map(Number);
  return b >= 64 && b <= 127 && c <= 255 && d <= 255;
};

function failure(status, message) {
  return Object.assign(new Error(message), { status });
}

async function readJson(request) {
  const chunks = [];
  let size = 0;
  for await (const chunk of request) {
    size += chunk.length;
    if (size > 4096) throw failure(413, '请求过长。');
    chunks.push(chunk);
  }
  try {
    const value = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    if (value && typeof value === 'object' && !Array.isArray(value)) return value;
  } catch {}
  throw failure(400, '请求格式错误。');
}

export function createBroker({ database, origin, maxDevices = 12, provision }) {
  if (!Number.isSafeInteger(maxDevices) || maxDevices < 2 || maxDevices > 100) throw Error('REMOTE4K_MAX_DEVICES must be 2–100');
  const data = existsSync(database)
    ? JSON.parse(readFileSync(database, 'utf8'))
    : { devices: {}, invites: {}, pairs: {} };
  mkdirSync(dirname(database), { recursive: true, mode: 0o700 });
  const save = () => {
    writeFileSync(database + '.next', JSON.stringify(data), { mode: 0o600 });
    renameSync(database + '.next', database);
  };
  const limits = new Map();
  const keyRequests = new Map();

  function limited(key, maximum) {
    const bucket = limits.get(key);
    if (!bucket || bucket.expiry <= now()) {
      if (limits.size >= 4096) return true;
      limits.set(key, { expiry: now() + minute, count: 1 });
      return false;
    }
    return ++bucket.count > maximum;
  }

  function cleanup() {
    for (const [key, bucket] of limits) if (bucket.expiry <= now()) limits.delete(key);
    let changed = false;
    for (const [key, invite] of Object.entries(data.invites)) {
      if (invite.expires <= now()) { delete data.invites[key]; changed = true; }
    }
    for (const [key, pair] of Object.entries(data.pairs)) {
      if (pair.status === 'pending' && pair.expires <= now()) { delete data.pairs[key]; changed = true; }
    }
    for (const [id, device] of Object.entries(data.devices)) {
      const inUse = Object.values(data.pairs).some(pair => pair.host === id || pair.controller === id)
        || Object.values(data.invites).some(invite => invite.host === id);
      if (!inUse && !device.enrolled && device.created < now() - 30 * minute) {
        delete data.devices[id]; changed = true;
      }
    }
    if (changed) save();
  }
  const timer = setInterval(cleanup, minute).unref();

  function identity(request) {
    const value = request.headers.authorization || '';
    if (!/^Bearer [a-f0-9]{64}$/.test(value)) throw failure(401, '设备授权无效。');
    return hash(value.slice(7));
  }

  function pairView(pair, id) {
    const isHost = pair.host === id;
    const peer = data.devices[isHost ? pair.controller : pair.host];
    const active = pair.status === 'approved';
    return {
      id: pair.id, role: isHost ? 'host' : 'controller', status: pair.status,
      peer: peer.name, ip: active ? (peer.ip || '') : '',
      code: pair.status === 'pending' ? pair.code : '',
      key: active ? pair.key : ''
    };
  }

  async function handle(request) {
    const route = request.url;
    if (request.method === 'GET' && route === '/health') return { ok: true };
    if (request.method !== 'POST' || !route.startsWith('/api/')) throw failure(404, '地址不存在。');
    const id = identity(request);
    if (limited('device:' + id, 80)) throw failure(429, '请求太频繁。');
    const input = await readJson(request);

    if (route === '/api/register') {
      if (data.devices[id]) return { id };
      if (limited('register:' + request.socket.remoteAddress, 20)
          || Object.keys(data.devices).length >= maxDevices) throw failure(429, '设备注册额度已用完。');
      data.devices[id] = { name: label(input.name) || 'Windows 电脑', created: now() };
      save();
      return { id };
    }
    const device = data.devices[id];
    if (!device) throw failure(401, '请重新注册本机。');
    const own = Object.values(data.pairs).filter(pair => pair.host === id || pair.controller === id);
    if (route === '/api/state') return { pairs: own.map(pair => pairView(pair, id)) };

    if (route === '/api/invite') {
      for (const [key, invite] of Object.entries(data.invites)) if (invite.host === id) delete data.invites[key];
      const invite = token();
      data.invites[hash(invite)] = { host: id, expires: now() + 10 * minute };
      save();
      return { url: origin + '/pair#' + invite };
    }
    if (route === '/api/claim') {
      const key = hex(input.invite) ? hash(input.invite) : '';
      const invite = data.invites[key];
      if (!invite || invite.expires <= now() || invite.host === id) throw failure(404, '邀请已失效或属于本机。');
      if (own.some(pair => pair.host === invite.host && pair.status !== 'revoked')) throw failure(409, '已有这台电脑的授权请求。');
      if (Object.keys(data.pairs).length >= maxDevices * 8) throw failure(429, '配对数量已达上限。');
      const pair = {
        id: token(), host: invite.host, controller: id, expires: now() + 10 * minute,
        code: String(randomInt(0, 1_000_000)).padStart(6, '0'), status: 'pending'
      };
      delete data.invites[key];
      data.pairs[pair.id] = pair;
      save();
      return pairView(pair, id);
    }
    if (route === '/api/decision' || route === '/api/revoke') {
      const pair = hex(input.id) && data.pairs[input.id];
      if (!pair || pair.host !== id) throw failure(404, '授权不存在。');
      if (route === '/api/revoke' || input.accept === false) {
        delete data.pairs[pair.id];
        save();
        return { ok: true };
      }
      if (input.accept !== true || pair.expires <= now() && pair.status !== 'approved') throw failure(409, '请求已过期。');
      if (pair.status === 'pending') {
        pair.status = 'approved';
        pair.key = token();
        delete pair.code;
        save();
      }
      return { ok: true };
    }
    if (route === '/api/enroll') {
      if (!own.some(pair => pair.status === 'approved')) throw failure(403, '请先完成设备授权。');
      if (keyRequests.has(id)) return keyRequests.get(id);
      if (device.lastKey && device.lastKey > now() - minute) throw failure(429, '请稍后重试入网。');
      const task = (async () => {
        const key = await provision();
        device.lastKey = now();
        device.enrolled = true;
        save();
        return { key };
      })();
      keyRequests.set(id, task);
      try { return await task; }
      finally { keyRequests.delete(id); }
    }
    if (route === '/api/address') {
      if (!own.some(pair => pair.status === 'approved')) throw failure(403, '请先完成设备授权。');
      if (!ip(input.ip)) throw failure(400, 'Tailscale 地址无效。');
      if (device.ip !== input.ip) {
        device.ip = input.ip;
        save();
      }
      return { ok: true };
    }
    throw failure(404, '地址不存在。');
  }

  const server = http.createServer({ requestTimeout: 15_000, headersTimeout: 10_000 }, async (request, response) => {
    response.setHeader('Cache-Control', 'no-store');
    response.setHeader('Referrer-Policy', 'no-referrer');
    response.setHeader('X-Content-Type-Options', 'nosniff');
    if (request.method === 'GET' && request.url === '/pair') {
      response.setHeader('Content-Type', 'text/html; charset=utf-8');
      response.setHeader('Content-Security-Policy', "default-src 'none'; script-src 'self'; base-uri 'none'; frame-ancestors 'none'");
      response.end('<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>Remote4K 邀请</title><h1>Remote4K 邀请</h1><p>在已运行过 Remote4K 的电脑上，点击下方链接打开程序。</p><p><a id="open">打开 Remote4K</a>　<button id="copy">复制邀请链接</button></p><p id="status"></p><script src="/pair.js" defer></script></html>');
      return;
    }
    if (request.method === 'GET' && request.url === '/pair.js') {
      response.setHeader('Content-Type', 'text/javascript; charset=utf-8');
      response.end("const code=location.hash.slice(1);if(/^[a-f0-9]{64}$/.test(code))document.querySelector('#open').href='remote4k://pair/'+code;document.querySelector('#copy').onclick=async()=>{try{await navigator.clipboard.writeText(location.href);document.querySelector('#status').textContent='已复制。'}catch{document.querySelector('#status').textContent='请从地址栏复制链接。'}};");
      return;
    }
    response.setHeader('Content-Type', 'application/json; charset=utf-8');
    try { response.end(JSON.stringify(await handle(request))); }
    catch (error) {
      response.statusCode = error.status || 500;
      response.end(JSON.stringify({ error: error.status ? error.message : '服务暂时不可用。' }));
      if (!error.status) console.error('Broker request failed:', error.code || 'internal');
    }
  });
  server.on('close', () => clearInterval(timer));
  return server;
}
