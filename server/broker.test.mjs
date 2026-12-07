import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { once } from 'node:events';
import test from 'node:test';
import { randomBytes } from 'node:crypto';
import { createBroker } from './broker.mjs';

test('approval gates enrollment and survives a restart until the host revokes access', async () => {
  const dir = await mkdtemp(join(tmpdir(), 'remote4k-test-'));
  let issued = 0;
  const settings = {
    database: join(dir, 'state.json'),
    origin: 'https://remote.example.test',
    provision: async () => 'test-key-' + ++issued
  };
  const host = randomBytes(32).toString('hex');
  const controller = randomBytes(32).toString('hex');
  const outsider = randomBytes(32).toString('hex');
  let server;
  async function start() {
    server = createBroker(settings).listen(0, '127.0.0.1');
    await once(server, 'listening');
  }
  async function request(path, key, body = {}, expectedStatus = 200) {
    const response = await fetch('http://127.0.0.1:' + server.address().port + '/api/' + path, {
      method: 'POST', headers: { Authorization: 'Bearer ' + key, 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    });
    assert.equal(response.status, expectedStatus, path);
    return response.json();
  }
  try {
    await start();
    for (const [index, device] of [host, controller, outsider].entries()) {
      await request('register', device, { name: 'PC ' + index });
    }
    const { url } = await request('invite', host);
    const invite = new URL(url).hash.slice(1);
    const pending = await request('claim', controller, { invite });
    assert.match(pending.code, /^\d{6}$/);
    assert.equal((await request('state', host)).pairs[0].code, pending.code);
    assert.equal(pending.key, '');
    await request('claim', outsider, { invite }, 404);
    await request('enroll', controller, {}, 403);
    await request('decision', controller, { id: pending.id, accept: true }, 404);
    await request('decision', host, { id: pending.id, accept: true });
    await request('decision', host, { id: pending.id, accept: true });
    assert.equal((await request('enroll', host)).key, 'test-key-1');
    assert.equal((await request('enroll', controller)).key, 'test-key-2');
    await request('address', host, { ip: '192.168.1.4' }, 400);
    await request('address', host, { ip: '100.112.7.14' });
    const approved = (await request('state', controller)).pairs[0];
    assert.equal(approved.ip, '100.112.7.14');
    assert.match(approved.key, /^[a-f0-9]{64}$/);
    assert.deepEqual((await request('state', outsider)).pairs, []);
    await new Promise(resolve => server.close(resolve));
    await start();
    assert.equal((await request('state', controller)).pairs[0].key, approved.key);
    await request('revoke', outsider, { id: pending.id }, 404);
    await request('revoke', host, { id: pending.id });
    assert.deepEqual((await request('state', controller)).pairs, []);
    await request('enroll', controller, {}, 403);
  } finally {
    if (server?.listening) await new Promise(resolve => server.close(resolve));
    await rm(dir, { recursive: true, force: true });
  }
});
