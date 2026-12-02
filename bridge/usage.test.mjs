import test from 'node:test';
import assert from 'node:assert/strict';
import { normalizeUsage, UsageMonitor } from './usage.mjs';

const now = 1796216400000;
const account = { account: { type: 'chatgpt', planType: 'plus', email: 'must-not-be-exposed@example.invalid' } };
const bucket = (primary, secondary = null, extra = {}) => ({ limitId: 'codex', planType: 'plus', primary, secondary, ...extra });
const window = (minutes, used = 17, resetsAt = 1796235034) => ({ windowDurationMins: minutes, usedPercent: used, resetsAt });
const response = (primary = window(300), secondary = window(10080, 3)) => ({ rateLimits: bucket(primary, secondary) });

test('Plus shows both actual quota windows with remaining percentages and reset times', () => {
  const usage = normalizeUsage(account, response(), now);
  assert.equal(usage.planLabel, 'ChatGPT Plus');
  assert.deepEqual(usage.windows.map(w => [w.key, w.usedPercent, w.remainingPercent, w.resetsAt]), [['fiveHour', 17, 83, 1796235034], ['weekly', 3, 97, 1796235034]]);
  assert.equal(usage.updatedAt, now / 1000);
  assert.ok(!JSON.stringify(usage).includes('must-not-be-exposed'));
});

test('window duration determines five-hour or weekly labels even when primary and secondary are swapped', () => {
  const usage = normalizeUsage(account, response(window(10080, 50), window(300, 20)), now);
  assert.deepEqual(usage.windows.map(w => w.key), ['fiveHour', 'weekly']);
  assert.equal(usage.windows[0].usedPercent, 20);
});

test('a weekly-only plan has one window and missing durations are never guessed from the plan', () => {
  assert.deepEqual(normalizeUsage(account, response(window(10080), null), now).windows.map(w => w.key), ['weekly']);
  const unknown = normalizeUsage(account, response(window(null), window(15)), now);
  assert.deepEqual(unknown.windows.map(w => w.label), ['15 分鐘用量', '主要額度']);
});

test('Codex bucket takes priority over other model buckets and can update a stale plan name', () => {
  const usage = normalizeUsage(account, { rateLimits: bucket(window(300, 99)), rateLimitsByLimitId: {
    other: bucket(window(300, 80)), codex: bucket(window(300, 12), null, { planType: 'pro' })
  } }, now);
  assert.equal(usage.planLabel, 'ChatGPT Pro');
  assert.equal(usage.windows[0].usedPercent, 12);
});

test('unsupported auth, missing percentages and signed-out states do not fabricate zero usage', () => {
  for (const authType of ['apiKey', 'amazonBedrock']) {
    const usage = normalizeUsage({ account: { type: authType } }, response(), now);
    assert.equal(usage.status, 'unsupported'); assert.deepEqual(usage.windows, []);
  }
  const missing = normalizeUsage(account, response({ windowDurationMins: 300, usedPercent: null }, null), now);
  assert.equal(missing.status, 'unavailable'); assert.deepEqual(missing.windows, []);
  assert.equal(normalizeUsage({ account: null }, {}, now).status, 'signedOut');
});

test('percentages are bounded while invalid reset times remain unknown', () => {
  const usage = normalizeUsage(account, response(window(300, 110, null), window(10080, -2, Infinity)), now);
  assert.deepEqual(usage.windows.map(w => [w.usedPercent, w.remainingPercent, w.resetsAt]), [[100, 0, null], [0, 100, null]]);
});

test('reads use only account endpoints and concurrent refreshes are coalesced', async () => {
  const calls = [];
  const rpc = { connect: async () => {}, request: async (method, params) => { calls.push([method, params]); return method === 'account/read' ? account : response(); } };
  const monitor = new UsageMonitor(rpc, () => {}, () => now);
  await Promise.all([monitor.refresh(), monitor.refresh()]);
  assert.deepEqual(calls, [['account/read', { refreshToken: false }], ['account/rateLimits/read', {}]]);
  assert.equal(monitor.state.status, 'ready');
});

test('a failed refresh preserves the last percentages and visibly marks them stale', async () => {
  let fail = false;
  const rpc = { connect: async () => {}, request: async method => { if (fail) throw new Error('offline'); return method === 'account/read' ? account : response(); } };
  const monitor = new UsageMonitor(rpc, () => {}, () => now);
  await monitor.refresh(); const previous = monitor.state.updatedAt;
  fail = true; await monitor.refresh();
  assert.equal(monitor.state.status, 'stale');
  assert.equal(monitor.state.updatedAt, previous);
  assert.equal(monitor.state.windows[0].usedPercent, 17);
  assert.equal(monitor.state.refreshing, false);
});

test('API-key login does not request subscription rate limits', async () => {
  const methods = [];
  const monitor = new UsageMonitor({ connect: async () => {}, request: async method => { methods.push(method); return { account: { type: 'apiKey' } }; } }, () => {}, () => now);
  await monitor.refresh();
  assert.deepEqual(methods, ['account/read']);
  assert.equal(monitor.state.planLabel, 'API 金鑰');
});

test('an account change discards an older request before its quota results can appear', async () => {
  let finishFirst, reads = 0;
  const first = new Promise(resolve => { finishFirst = resolve; });
  const history = [];
  const rpc = { connect: async () => {}, request: async method => {
    if (method === 'account/read') return ++reads === 1 ? first : { account: { type: 'apiKey' } };
    throw new Error('A discarded account must not request old rate limits');
  } };
  const monitor = new UsageMonitor(rpc, state => history.push(state), () => now);
  const initial = monitor.refresh(); await new Promise(resolve => setImmediate(resolve));
  monitor.accountChanged(); finishFirst(account); await initial;
  await new Promise(resolve => setImmediate(resolve));
  if (monitor.pending) await monitor.pending;
  assert.equal(monitor.state.planLabel, 'API 金鑰');
  assert.ok(!history.some(state => state.windows.length));
});
