const plans = {
  free: 'ChatGPT Free', go: 'ChatGPT Go', plus: 'ChatGPT Plus', pro: 'ChatGPT Pro',
  prolite: 'ChatGPT Pro Lite', promax: 'ChatGPT Pro Max', team: 'ChatGPT Team',
  business: 'ChatGPT Business', self_serve_business_prolite: 'ChatGPT Business Pro Lite',
  self_serve_business_usage_based: 'ChatGPT Business', enterprise: 'ChatGPT Enterprise',
  ent26: 'ChatGPT Enterprise', enterprise_cbp_automation: 'ChatGPT Enterprise',
  enterprise_cbp_usage_based: 'ChatGPT Enterprise', edu: 'ChatGPT Edu',
  edu_plus: 'ChatGPT Edu Plus', edu_pro: 'ChatGPT Edu Pro'
};
const unsupportedAuth = new Set(['apiKey', 'amazonBedrock', 'bedrockApiKey']);
const seconds = now => Math.floor(now / 1000);

export function planLabel(plan, authType = '') {
  if (authType === 'apiKey') return 'API 金鑰';
  if (['amazonBedrock', 'bedrockApiKey'].includes(authType)) return 'Amazon Bedrock';
  if (!plan || plan === 'unknown') return authType ? '方案未提供' : '尚未辨識方案';
  return plans[plan] || `ChatGPT（${plan}）`;
}

export function usageWindow(raw, slot) {
  if (!raw || typeof raw.usedPercent !== 'number' || !Number.isFinite(raw.usedPercent)) return null;
  const minutes = typeof raw.windowDurationMins === 'number' && Number.isFinite(raw.windowDurationMins) && raw.windowDurationMins > 0 && raw.windowDurationMins <= 2147483647
    ? Math.round(raw.windowDurationMins) : null;
  const used = Math.min(100, Math.max(0, raw.usedPercent));
  let key = slot, label = slot === 'primary' ? '主要額度' : '次要額度';
  if (minutes === 300) { key = 'fiveHour'; label = '五小時用量'; }
  else if (minutes === 10080) { key = 'weekly'; label = '每週用量'; }
  else if (minutes !== null) label = minutes % 1440 === 0 ? `${minutes / 1440} 天用量` : minutes % 60 === 0 ? `${minutes / 60} 小時用量` : `${minutes} 分鐘用量`;
  const reset = raw.resetsAt;
  return { key, label, windowMinutes: minutes, usedPercent: used, remainingPercent: Math.round((100 - used) * 100) / 100,
    resetsAt: typeof reset === 'number' && Number.isFinite(reset) && reset > 0 && reset <= 253402300799 ? Math.floor(reset) : null };
}

export function normalizeUsage(accountResult, limitsResult = {}, now = Date.now()) {
  const account = accountResult?.account;
  const authType = account?.type || '';
  const buckets = limitsResult?.rateLimitsByLimitId;
  const bucket = buckets?.codex || limitsResult?.rateLimits || null;
  const suppliedPlan = bucket?.planType && bucket.planType !== 'unknown' ? bucket.planType : account?.planType || '';
  const base = { planType: suppliedPlan, planLabel: planLabel(suppliedPlan, authType), authType,
    windows: [], status: 'ready', refreshing: false, updatedAt: seconds(now), message: '',
    ordinaryUsageAllowed: typeof limitsResult?.ordinaryUsageAllowed === 'boolean' ? limitsResult.ordinaryUsageAllowed : null };
  if (!account) return { ...base, planLabel: '尚未登入', status: 'signedOut', message: '請先在 Codex 登入帳戶，才能讀取方案與用量。' };
  if (unsupportedAuth.has(authType)) return { ...base, status: 'unsupported', message: '目前登入模式不提供 ChatGPT 訂閱額度。' };
  const windows = [usageWindow(bucket?.primary, 'primary'), usageWindow(bucket?.secondary, 'secondary')].filter(Boolean)
    .sort((a, b) => (a.windowMinutes ?? Infinity) - (b.windowMinutes ?? Infinity));
  return { ...base, windows, status: windows.length ? 'ready' : 'unavailable',
    message: !windows.length ? '服務尚未提供用量資料。' : base.ordinaryUsageAllowed === false ? '服務目前標示方案內用量暫不可用；請以 Codex 畫面為準。' : '帳戶共用額度 · 每分鐘自動更新' };
}

export class UsageMonitor {
  constructor(rpc, onChange, now = Date.now) {
    this.rpc = rpc; this.onChange = onChange; this.now = now;
    this.pending = null; this.generation = 0; this.repeat = false; this.closed = false;
    this.state = { planLabel: '正在辨識方案…', planType: '', authType: '', windows: [], status: 'loading', refreshing: false, updatedAt: null, message: '正在讀取 Codex 帳戶用量…' };
  }
  publish(state) { if (!this.closed) { this.state = state; this.onChange(state); } }
  refresh() {
    if (this.closed) return Promise.resolve(this.state);
    if (this.pending) return this.pending;
    const generation = this.generation;
    this.publish({ ...this.state, refreshing: true });
    this.pending = this.read(generation).finally(() => {
      this.pending = null;
      if (this.repeat && !this.closed) { this.repeat = false; void this.refresh(); }
    });
    return this.pending;
  }
  async read(generation) {
    try {
      await this.rpc.connect();
      const account = await this.rpc.request('account/read', { refreshToken: false });
      if (this.closed || generation !== this.generation) return this.state;
      // Account reads and rate-limit reads never start a turn or change the login.
      const limits = !account.account || unsupportedAuth.has(account.account.type) ? {} : await this.rpc.request('account/rateLimits/read', {});
      if (!this.closed && generation === this.generation) this.publish(normalizeUsage(account, limits, this.now()));
    } catch {
      if (!this.closed && generation === this.generation) this.publish({ ...this.state, refreshing: false,
        status: this.state.windows.length ? 'stale' : 'unavailable', message: this.state.windows.length
          ? '暫時無法更新；目前顯示上次讀取的用量。' : '暫時無法取得方案或用量，稍後會自動重試。' });
    }
    return this.state;
  }
  accountChanged() {
    if (this.closed) return;
    this.generation++;
    this.publish({ planLabel: '正在辨識方案…', planType: '', authType: '', windows: [], status: 'loading', refreshing: false, updatedAt: null, message: '帳戶已變更，正在重新讀取…' });
    if (this.pending) this.repeat = true;
    else void this.refresh();
  }
  close() { this.closed = true; this.generation++; }
}
