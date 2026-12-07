import { createBroker } from './broker.mjs';

const origin = new URL(process.env.REMOTE4K_URL ?? '');
if (origin.protocol !== 'https:' || origin.href !== origin.origin + '/') {
  throw Error('REMOTE4K_URL must be an HTTPS origin without a path');
}
const clientId = process.env.TS_CLIENT_ID;
const clientSecret = process.env.TS_CLIENT_SECRET;
if (!clientId || !clientSecret) throw Error('TS_CLIENT_ID and TS_CLIENT_SECRET are required');

let accessToken;
let refreshAt = 0;
async function checked(url, options) {
  const response = await fetch(url, { ...options, signal: AbortSignal.timeout(12_000), redirect: 'error' });
  if (!response.ok) throw Object.assign(Error('Tailscale API request failed'), { code: 'tailscale-' + response.status });
  return response.json();
}
async function provision() {
  if (Date.now() >= refreshAt) {
    const auth = await checked('https://api.tailscale.com/api/v2/oauth/token', {
      method: 'POST',
      body: new URLSearchParams({ grant_type: 'client_credentials', client_id: clientId, client_secret: clientSecret })
    });
    accessToken = auth.access_token;
    refreshAt = Date.now() + Math.max(0, Number(auth.expires_in) - 60) * 1000;
  }
  const result = await checked('https://api.tailscale.com/api/v2/tailnet/-/keys', {
    method: 'POST',
    headers: { Authorization: 'Bearer ' + accessToken, 'Content-Type': 'application/json' },
    body: JSON.stringify({
      expirySeconds: 600,
      capabilities: { devices: { create: {
        reusable: false, ephemeral: false, preauthorized: true, tags: ['tag:remote4k']
      } } },
      description: 'Remote4K approved device'
    })
  });
  if (typeof result.key !== 'string' || !result.key.startsWith('tskey-auth-')) throw Error('Invalid Tailscale auth key');
  return result.key;
}

createBroker({
  database: process.env.REMOTE4K_DB ?? './data/state.json',
  origin: origin.origin,
  maxDevices: Number(process.env.REMOTE4K_MAX_DEVICES ?? 12),
  provision
}).listen(Number(process.env.PORT ?? 8765), process.env.HOST ?? '127.0.0.1');
