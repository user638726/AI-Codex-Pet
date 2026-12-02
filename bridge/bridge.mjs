import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { StringDecoder } from 'node:string_decoder';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';
import { UsageMonitor } from './usage.mjs';
import { randomUUID } from 'node:crypto';

const uuid = /^[a-zA-Z0-9][a-zA-Z0-9_-]{7,100}$/;
const compact = s => String(s || '').replace(/\s+/g, ' ').trim();
const kind = s => String(s || '').replace(/[_/-]/g, '').toLowerCase();
const textOf = item => typeof item?.text === 'string' ? item.text :
  (item?.content || []).filter(x => ['text', 'input_text', 'output_text'].includes(x.type)).map(x => x.text || '').join('\n');

export class RolloutTail {
  constructor(file) {
    this.file = file;
    this.offset = 0;
    this.fragment = '';
    this.decoder = new StringDecoder('utf8');
    this.initialized = false;
    this.status = 'idle';
    this.turnId = '';
    this.messages = [];
    this.lastTerminal = '';
    this.lastTimestamp = '';
  }
  addMessage(role, text) {
    if (!text?.trim()) return;
    text = text.slice(-8000);
    if (this.messages.at(-1)?.text === text && this.messages.at(-1)?.role === role) return;
    this.messages.push({ role, text });
    this.messages = this.messages.slice(-6);
  }
  consume(row, events) {
    const p = row.payload || {};
    this.lastTimestamp = row.timestamp || this.lastTimestamp;
    const type = kind(p.type);
    const terminal = (state, key) => {
      this.status = state;
      if (key && key !== this.lastTerminal) {
        this.lastTerminal = key;
        events.push({ status: state, key, turnId: this.turnId, timestamp: row.timestamp });
      }
    };
    if (row.type === 'event_msg') {
      if (['taskstarted', 'turnstarted'].includes(type)) {
        this.status = 'working';
        this.turnId = p.turn_id || p.turnId || p.turn?.id || row.timestamp || '';
      } else if (['taskcomplete', 'taskcompleted', 'turncomplete', 'turncompleted'].includes(type)) {
        this.turnId = p.turn_id || p.turnId || p.turn?.id || this.turnId;
        const state = kind(p.turn?.status || p.status);
        if (p.last_agent_message) this.addMessage('assistant', p.last_agent_message);
        terminal(state === 'failed' ? 'failed' : state === 'interrupted' ? 'interrupted' : 'completed', `turn:${this.turnId || row.timestamp}`);
      } else if (['turnaborted', 'taskaborted'].includes(type)) {
        terminal('interrupted', `turn:${p.turn_id || this.turnId || row.timestamp}`);
      } else if (['agentmessage', 'usermessage'].includes(type)) {
        this.addMessage(type === 'agentmessage' ? 'assistant' : 'user', p.message);
      } else if (type === 'itemcompleted') {
        const item = p.item || {};
        const itemKind = kind(item.type);
        if (['agentmessage', 'usermessage'].includes(itemKind)) {
          this.addMessage(itemKind === 'agentmessage' ? 'assistant' : 'user', textOf(item));
        }
      }
    } else if (row.type === 'response_item' && p.type === 'message') {
      if (['user', 'assistant'].includes(p.role)) this.addMessage(p.role, textOf(p));
      // Completion notifications use task/turn events, not intermediate assistant messages.
      if (p.role === 'assistant' && ['final', 'final_answer'].includes(p.phase)) this.status = 'completed';
      else if (p.role === 'assistant') this.status = 'working';
    } else if (row.type === 'response_item' && ['function_call', 'custom_tool_call', 'reasoning'].includes(p.type)) {
      this.status = 'working';
    }
  }
  poll() {
    const events = [];
    let fd;
    try {
      const stat = fs.statSync(this.file);
      if (stat.size < this.offset) {
        this.offset = 0; this.fragment = ''; this.decoder = new StringDecoder('utf8');
      }
      if (stat.size === this.offset) { this.initialized = true; return []; }
      const firstRead = !this.initialized;
      let skipPartial = false;
      if (firstRead && stat.size > 1024 * 1024) {
        this.offset = stat.size - 1024 * 1024;
        skipPartial = true;
      }
      fd = fs.openSync(this.file, 'r');
      const bytes = Buffer.alloc(Math.min(stat.size - this.offset, 2 * 1024 * 1024));
      const count = fs.readSync(fd, bytes, 0, bytes.length, this.offset);
      this.offset += count;
      const lines = (this.fragment + this.decoder.write(bytes.subarray(0, count))).split('\n');
      this.fragment = lines.pop() || '';
      if (skipPartial) lines.shift();
      for (const line of lines) {
        try { this.consume(JSON.parse(line), events); } catch { /* A partial or unrelated log entry is harmless. */ }
      }
      this.initialized = true;
      return firstRead ? [] : events;
    } catch { return []; }
    finally { if (fd !== undefined) fs.closeSync(fd); }
  }
}

export class ThreadCatalog {
  constructor(home, dbPath) { this.home = home; this.dbPath = dbPath; this.db = null; this.lastError = ''; }
  list() {
    try {
      if (!this.db) {
        const file = this.dbPath || fs.readdirSync(this.home).filter(x => /^state_\d+\.sqlite$/.test(x))
          .sort((a, b) => Number(b.match(/\d+/)[0]) - Number(a.match(/\d+/)[0]))[0];
        if (!file) throw new Error('找不到本機 Codex 聊天資料庫');
        this.db = new DatabaseSync(path.isAbsolute(file) ? file : path.join(this.home, file), { readOnly: true });
        this.db.exec('PRAGMA query_only=ON; PRAGMA busy_timeout=500;');
      }
      const columns = this.db.prepare('PRAGMA table_info(threads)').all().map(x => x.name);
      const desired = ['id', 'rollout_path', 'cwd', 'title', 'name', 'updated_at', 'source', 'thread_source', 'model_provider', 'model'];
      const selected = desired.filter(x => columns.includes(x));
      const rows = this.db.prepare(`SELECT ${selected.join(',')} FROM threads WHERE archived=0 ORDER BY updated_at DESC LIMIT 150`).all();
      const names = this.indexNames();
      this.lastError = '';
      return rows.filter(r => !/subagent|guardian|reviewer/i.test(`${r.source} ${r.thread_source}`))
        .slice(0, 40).map(r => ({ id: r.id, title: compact(r.name || names.get(r.id) || r.title).slice(0, 100) || '未命名聊天',
          cwd: (r.cwd || '').replace(/^\\\\\?\\/, ''), rolloutPath: r.rollout_path,
          updatedAt: r.updated_at, model: r.model || '', provider: r.model_provider || '' }));
    } catch (e) {
      this.lastError = e.message;
      try { this.db?.close(); } catch {}
      this.db = null;
      return this.fallback();
    }
  }
  indexNames() {
    const names = new Map();
    try {
      const lines = fs.readFileSync(path.join(this.home, 'session_index.jsonl'), 'utf8').split('\n');
      for (const line of lines) { try { const r = JSON.parse(line); names.set(r.id, r.thread_name); } catch {} }
    } catch {}
    return names;
  }
  fallback() {
    const names = this.indexNames();
    const result = [];
    try {
      const base = path.join(this.home, 'sessions');
      const files = fs.readdirSync(base, { recursive: true }).filter(x => x.endsWith('.jsonl')).sort().reverse();
      for (const file of files) {
        const id = path.basename(file).match(/([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\.jsonl$/i)?.[1];
        if (!id || !names.has(id) || /guardian review/i.test(names.get(id))) continue;
        result.push({ id, title: names.get(id), cwd: '', rolloutPath: path.join(base, file), updatedAt: Math.floor(fs.statSync(path.join(base, file)).mtimeMs / 1000), model: '', provider: '' });
        if (result.length >= 40) break;
      }
    } catch {}
    return result;
  }
}

export function findCodex() {
  if (process.env.CODEX_BIN && fs.existsSync(process.env.CODEX_BIN)) return process.env.CODEX_BIN;
  for (const dir of (process.env.PATH || '').split(path.delimiter)) {
    const file = path.join(dir, 'codex.exe');
    if (fs.existsSync(file)) return file;
  }
  for (const base of [path.join(process.env.LOCALAPPDATA || '', 'OpenAI', 'Codex', 'bin'), 'C:\\Program Files\\WindowsApps']) {
    try {
      if (fs.existsSync(path.join(base, 'codex.exe'))) return path.join(base, 'codex.exe');
      for (const name of fs.readdirSync(base).filter(x => x.startsWith('OpenAI.Codex_')).sort().reverse()) {
        const file = path.join(base, name, 'app', 'resources', 'codex.exe');
        if (fs.existsSync(file)) return file;
      }
    } catch {}
  }
  throw new Error('找不到 Codex 執行檔，請安裝或開啟 Codex 後重新啟動小寵物。');
}

export class AppServer {
  constructor(home, onEvent) { this.home = home; this.onEvent = onEvent; this.pending = new Map(); this.sequence = 1; this.ready = false; this.child = null; this.connecting = null; }
  request(method, params, timeout = 30000) {
    if (!this.child || this.child.exitCode !== null || this.child.killed) return Promise.reject(new Error('Codex 連線已中斷'));
    const id = this.sequence++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        const submitting = ['turn/start', 'thread/queue/add'].includes(method);
        const e = new Error(submitting ? 'Codex 尚未確認，請先到原聊天及待處理佇列檢查是否收到，再決定是否重試。' : '本機 Codex 連線逾時，請確認 Codex 已安裝並可以啟動。');
        e.uncertain = submitting; reject(e);
      }, timeout);
      this.pending.set(id, { resolve, reject, timer, method });
      this.child.stdin.write(JSON.stringify({ id, method, params }) + '\n');
    });
  }
  async connect() {
    if (this.ready) return;
    if (this.connecting) return this.connecting;
    this.connecting = this.start().catch(e => { this.child?.kill(); this.ready = false; throw e; }).finally(() => { this.connecting = null; });
    return this.connecting;
  }
  async start() {
    const cli = findCodex();
    const useProxy = fs.existsSync(path.join(this.home, 'app-server-control', 'app-server-control.sock'));
    this.mode = useProxy ? 'shared' : 'stdio';
    const child = spawn(cli, ['app-server', ...(useProxy ? ['proxy'] : ['--stdio'])], {
      windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, CODEX_HOME: this.home }
    });
    this.child = child;
    this.lastError = '';
    this.child.stderr.on('data', b => { this.lastError = (this.lastError + b.toString('utf8')).slice(-4000); });
    this.child.stdin.on('error', () => {});
    this.child.on('error', e => { if (this.child === child) this.disconnected(e); });
    this.child.on('exit', () => { if (this.child === child) this.disconnected(new Error(this.lastError.trim() || 'Codex 連線已結束')); });
    createInterface({ input: this.child.stdout }).on('line', line => {
      let msg; try { msg = JSON.parse(line); } catch { return; }
      if (msg.id !== undefined && !msg.method) {
        const entry = this.pending.get(msg.id);
        if (!entry) return;
        clearTimeout(entry.timer); this.pending.delete(msg.id);
        if (msg.error) { const error = new Error(msg.error.message || JSON.stringify(msg.error)); error.code = msg.error.code; entry.reject(error); }
        else entry.resolve(msg.result);
      } else if (msg.method && msg.id !== undefined) {
        // This prototype cannot execute desktop-owned tools or approval dialogs.
        // Return a real protocol error so the model is not left waiting forever.
        this.child.stdin.write(JSON.stringify({ id: msg.id, error: { code: -32601, message: 'The Momo prototype cannot handle desktop tools or approval requests. Ask the user to continue this work in Codex Desktop.' } }) + '\n');
        this.onEvent({ type: 'attention', threadId: msg.params?.threadId || '', message: '這個回合需要桌面工具或授權，小寵物無法處理。請在原 Codex 聊天繼續。' });
      } else if (msg.method) this.onEvent({ type: 'rpcEvent', method: msg.method, params: msg.params });
    });
    await this.request('initialize', { clientInfo: { name: 'codex_desktop_pet', title: 'Momo Desktop Pet', version: '0.1.3' }, capabilities: { experimentalApi: true } }, 15000);
    this.child.stdin.write(JSON.stringify({ method: 'initialized', params: {} }) + '\n');
    this.ready = true;
  }
  disconnected(error) {
    this.ready = false;
    for (const entry of this.pending.values()) {
      clearTimeout(entry.timer);
      const failure = new Error(error.message);
      failure.uncertain = ['turn/start', 'thread/queue/add'].includes(entry.method);
      entry.reject(failure);
    }
    this.pending.clear();
  }
  close() { this.child?.kill(); }
}

export async function sendToThread(rpc, threadId, text, clientUserMessageId = randomUUID()) {
  if (!uuid.test(threadId)) throw new Error('請先選擇有效的聊天');
  if (!text?.trim()) throw new Error('請先輸入回覆');
  if (text.length > 24000) throw new Error('原型每則訊息上限為 24,000 字');
  await rpc.connect();
  const result = await rpc.request('thread/read', { threadId, includeTurns: false });
  if (result?.thread?.id !== threadId) throw new Error('聊天識別碼不一致，已停止傳送。');
  // The desktop owns the active writer. Persist input through Codex's external
  // queue so its original owner can consume it with the existing settings/tools.
  const resultQueue = await rpc.request('thread/queue/add', { threadId, clientUserMessageId, input: [{ type: 'text', text }] });
  const queued = resultQueue?.queuedSubmission;
  if (!queued?.id || queued.clientUserMessageId !== clientUserMessageId || textOf({ content: queued.input }) !== text) {
    const error = new Error('Codex 沒有回傳一致的排隊確認，請先到原聊天及待處理佇列檢查。');
    error.uncertain = true;
    throw error;
  }
  return { delivery: 'queued', queuedSubmissionId: queued.id, clientUserMessageId };
}

function run() {
  const home = process.env.CODEX_HOME || path.join(os.homedir(), '.codex');
  const catalog = new ThreadCatalog(home, process.env.PET_STATE_DB);
  const tails = new Map();
  const threads = new Map();
  const sending = new Set();
  const emit = data => process.stdout.write(JSON.stringify(data) + '\n');
  let usage;
  const rpc = new AppServer(home, event => {
    if (event.type !== 'rpcEvent') emit(event);
    else if (event.method === 'error') emit({ type: 'attention', threadId: event.params?.threadId || '', message: event.params?.error?.message || 'Codex 發生錯誤，請查看原聊天。' });
    else if (event.method === 'account/updated') usage?.accountChanged();
  });
  usage = new UsageMonitor(rpc, state => emit({ type: 'usage', usage: state }));
  const poll = () => {
    try {
      const rows = catalog.list();
      threads.clear();
      const snapshot = rows.map(row => {
        threads.set(row.id, row);
        let tail = tails.get(row.id);
        if (!tail || tail.file !== row.rolloutPath) { tail = new RolloutTail(row.rolloutPath); tails.set(row.id, tail); }
        for (const event of tail.poll()) emit({ type: 'notification', threadId: row.id, title: row.title, ...event });
        return { ...row, rolloutPath: undefined, status: tail.status, messages: tail.messages, lastTimestamp: tail.lastTimestamp };
      });
      emit({ type: 'snapshot', threads: snapshot, mode: catalog.lastError ? 'fallback' : 'local', warning: rows.length ? '' : '尚未找到本機 Codex 聊天。請先在這台電腦建立一個聊天。' });
    } catch (e) { emit({ type: 'error', message: e.message }); }
  };
  poll();
  const timer = setInterval(poll, 2500);
  void usage.refresh();
  const usageTimer = setInterval(() => { void usage.refresh(); }, 60000);
  const input = createInterface({ input: process.stdin });
  input.on('line', async line => {
    let cmd; try { cmd = JSON.parse(line); } catch { return; }
    if (cmd.type === 'refresh') { poll(); void usage.refresh(); return; }
    if (cmd.type === 'refreshUsage') { void usage.refresh(); return; }
    if (cmd.type === 'shutdown') { clearInterval(timer); clearInterval(usageTimer); usage.close(); rpc.close(); process.exit(0); }
    if (cmd.type !== 'send') return;
    const { requestId, threadId, text } = cmd;
    if (!threads.has(threadId) || sending.has(threadId)) {
      emit({ type: 'sendFailed', requestId, threadId, message: '請重新選擇聊天，或等前一則訊息傳送完成。', uncertain: false }); return;
    }
    sending.add(threadId);
    try { const result = await sendToThread(rpc, threadId, text, requestId); emit({ type: 'sendAccepted', requestId, threadId, ...result }); }
    catch (e) { emit({ type: 'sendFailed', requestId, threadId, message: e.message, errorCode: e.code, uncertain: !!e.uncertain }); }
    finally { sending.delete(threadId); }
  });
  input.on('close', () => { clearInterval(timer); clearInterval(usageTimer); usage.close(); rpc.close(); process.exit(0); });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) run();
