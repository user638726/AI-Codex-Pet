import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { AppServer, RolloutTail, sendToThread } from './bridge.mjs';

const root = path.resolve('.work/tests');
fs.mkdirSync(root, { recursive: true });
const entry = (type, payload, timestamp = '2026-12-02T13:00:00Z') => JSON.stringify({ type, payload, timestamp }) + '\n';

test('startup suppresses historical completion and reports a new completion once', () => {
  const file = path.join(root, 'completion.jsonl');
  fs.writeFileSync(file, entry('event_msg', { type: 'task_started', turn_id: 'old' }) + entry('event_msg', { type: 'task_complete', turn_id: 'old' }));
  const tail = new RolloutTail(file);
  assert.deepEqual(tail.poll(), []);
  fs.appendFileSync(file, entry('event_msg', { type: 'task_started', turn_id: 'new' }));
  assert.deepEqual(tail.poll(), []);
  assert.equal(tail.status, 'working');
  fs.appendFileSync(file, entry('response_item', { type: 'message', role: 'assistant', phase: 'final', content: [{ type: 'output_text', text: '完成了！' }] }));
  assert.deepEqual(tail.poll(), []);
  fs.appendFileSync(file, entry('event_msg', { type: 'task_complete', turn_id: 'new', last_agent_message: '完成了！' }));
  const events = tail.poll();
  assert.equal(events.length, 1);
  assert.equal(events[0].status, 'completed');
  assert.equal(tail.messages.at(-1).text, '完成了！');
  fs.appendFileSync(file, entry('event_msg', { type: 'task_complete', turn_id: 'new' }));
  assert.deepEqual(tail.poll(), []);
});

test('partial UTF-8 writes wait for the full JSON line', () => {
  const file = path.join(root, 'utf8.jsonl');
  fs.writeFileSync(file, '');
  const tail = new RolloutTail(file); tail.poll();
  const bytes = Buffer.from(entry('response_item', { type: 'message', role: 'assistant', content: [{ type: 'output_text', text: '你好，小寵物 🐱' }] }));
  const split = bytes.indexOf(Buffer.from('寵')) + 1;
  fs.appendFileSync(file, bytes.subarray(0, split)); tail.poll();
  assert.equal(tail.messages.length, 0);
  fs.appendFileSync(file, bytes.subarray(split)); tail.poll();
  assert.equal(tail.messages[0].text, '你好，小寵物 🐱');
});

test('a changed selection cannot redirect an already captured send', async () => {
  const a = '01a236e2-3c4c-7b91-a64d-9bf85ab5aeae';
  let selected = a;
  const calls = [];
  const rpc = { connect: async () => { selected = 'different-chat'; }, request: async (method, params) => {
    calls.push({ method, params });
    return method === 'thread/read' ? { thread: { id: params.threadId, status: { type: 'notLoaded' } } } : { queuedSubmission: { id: 'queued-item', clientUserMessageId: params.clientUserMessageId, input: params.input } };
  } };
  await sendToThread(rpc, selected, 'literal text $(do-not-execute)');
  assert.equal(selected, 'different-chat');
  assert.equal(calls[1].params.threadId, a);
  assert.equal(calls[1].params.input[0].text, 'literal text $(do-not-execute)');
  assert.deepEqual(Object.keys(calls[1].params).sort(), ['clientUserMessageId', 'input', 'threadId']);
  assert.deepEqual(calls.map(call => call.method), ['thread/read', 'thread/queue/add']);
});

test('a mismatched chat never receives queued input', async () => {
  for (const response of [{ id: 'wrong-thread', status: { type: 'idle' } }]) {
    const methods = [];
    const rpc = { connect: async () => {}, request: async method => { methods.push(method); return { thread: response }; } };
    await assert.rejects(sendToThread(rpc, 'target-thread', 'reply'));
    assert.deepEqual(methods, ['thread/read']);
  }
});

test('missing acceptance is marked uncertain rather than safe to retry', async () => {
  const rpc = { connect: async () => {}, request: async method => method === 'thread/read' ? { thread: { id: 'target-thread', status: { type: 'idle' } } } : {} };
  await assert.rejects(sendToThread(rpc, 'target-thread', 'reply'), e => e.uncertain === true);
});

test('a desktop-owned active thread receives input through the external queue without resuming it', async () => {
  const calls = [];
  const rpc = { connect: async () => {}, request: async (method, params) => {
    calls.push(method);
    if (method === 'thread/resume') throw new Error('already has an active writer');
    if (method === 'thread/read') return { thread: { id: 'target-thread', status: { type: 'active' } } };
    return { queuedSubmission: { id: 'queue-1', clientUserMessageId: params.clientUserMessageId, input: params.input } };
  } };
  const result = await sendToThread(rpc, 'target-thread', 'active reply', 'message-1');
  assert.equal(result.delivery, 'queued'); assert.equal(result.queuedSubmissionId, 'queue-1');
  assert.deepEqual(calls, ['thread/read', 'thread/queue/add']);
});

test('a mismatched queue receipt never clears a draft as successfully delivered', async () => {
  for (const queued of [{ id: 'queue-1', clientUserMessageId: 'different', input: [{ type: 'text', text: 'reply' }] },
    { id: 'queue-1', clientUserMessageId: 'message-1', input: [{ type: 'text', text: 'different reply' }] }]) {
    const rpc = { connect: async () => {}, request: async method => method === 'thread/read'
      ? { thread: { id: 'target-thread' } } : { queuedSubmission: queued } };
    await assert.rejects(sendToThread(rpc, 'target-thread', 'reply', 'message-1'), error => error.uncertain === true);
  }
});

test('queue timeouts and disconnects are uncertain while read-only timeouts are safe to retry', async () => {
  const rpc = new AppServer('', () => {});
  rpc.child = { exitCode: null, killed: false, stdin: { write: () => {} } };
  await assert.rejects(rpc.request('thread/queue/add', {}, 5), error => error.uncertain === true);
  await assert.rejects(rpc.request('thread/read', {}, 5), error => error.uncertain === false);
  const pending = rpc.request('thread/queue/add', {}, 1000);
  rpc.disconnected(new Error('connection lost'));
  await assert.rejects(pending, error => error.uncertain === true);
});

test('the current Codex final_answer phase updates completion state without generating a duplicate notification', () => {
  const file = path.join(root, 'final-answer.jsonl'); fs.writeFileSync(file, '');
  const tail = new RolloutTail(file); tail.poll();
  fs.appendFileSync(file, entry('event_msg', { type: 'task_started', turn_id: 'current' })); tail.poll();
  fs.appendFileSync(file, entry('response_item', { type: 'message', role: 'assistant', phase: 'final_answer', content: [{ type: 'output_text', text: 'done' }] }));
  assert.deepEqual(tail.poll(), []); assert.equal(tail.status, 'completed');
  fs.appendFileSync(file, entry('event_msg', { type: 'task_complete', turn_id: 'current' }));
  assert.equal(tail.poll().length, 1);
});
