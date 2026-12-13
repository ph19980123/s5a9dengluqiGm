/* =============================================================
   S5A9 WebView2 登录器 · 前端逻辑
   与宿主的唯一通道：window.chrome.webview.postMessage({id, cmd, args})
   宿主回：{id, ok, data|error}；宿主主动推：{event, ...}
   ============================================================= */
'use strict';

const $ = (sel) => document.querySelector(sel);
const $$ = (sel) => Array.from(document.querySelectorAll(sel));

const app = $('#app');
const pending = new Map();
let seq = 0;
let state = null;
let brand = null;
let mode = 'login';       // login | register
let busy = false;

/* ---------------- 账号 / 口令规则（v2.1.1：范围来自 launcher.json 的 register 块） ----------------
   默认口径与 CoreRules 一致（账号 1–30、口令 6–64）。服主在 register 块里改了范围/提示，
   界面就按配置走；这里只做体验前置校验，服务端仍是最终裁决（错误码由宿主翻译）。 */
const REG_DEFAULT = {
  enabled: true,
  minAccount: 1,
  maxAccount: 30,
  minPassword: 6,
  maxPassword: 64,
  hint: '',
  closedMessage: '本服未开放自助注册，请联系管理员开通',
  accountMessage: '账号需 1–30 位字母/数字/下划线/减号',
  passwordMessage: '密码需 6–64 个字符',
};
let regPolicy = { ...REG_DEFAULT };
const ACCOUNT_RE = /^[A-Za-z0-9_-]+$/;

function regInt(v, fallback) {
  const n = Number(v);
  return Number.isFinite(n) && n >= 1 ? Math.round(n) : fallback;
}

/** 把宿主 getState().register 落成界面用的策略（缺字段逐项回落默认值）。 */
function applyRegisterPolicy(reg) {
  const r = reg && typeof reg === 'object' ? reg : {};
  const p = { ...REG_DEFAULT };
  p.enabled = r.enabled === undefined ? true : !!r.enabled;
  p.minAccount = regInt(r.minAccount, REG_DEFAULT.minAccount);
  p.maxAccount = regInt(r.maxAccount, REG_DEFAULT.maxAccount);
  p.minPassword = regInt(r.minPassword, REG_DEFAULT.minPassword);
  p.maxPassword = regInt(r.maxPassword, REG_DEFAULT.maxPassword);
  if (p.minAccount > p.maxAccount) { const t = p.minAccount; p.minAccount = p.maxAccount; p.maxAccount = t; }
  if (p.minPassword > p.maxPassword) { const t = p.minPassword; p.minPassword = p.maxPassword; p.maxPassword = t; }
  p.hint = typeof r.hint === 'string' ? r.hint.trim() : '';
  p.closedMessage = r.closedMessage || REG_DEFAULT.closedMessage;
  p.accountMessage = r.accountMessage || ('账号需 ' + p.minAccount + '–' + p.maxAccount + ' 位字母/数字/下划线/减号');
  p.passwordMessage = r.passwordMessage || ('密码需 ' + p.minPassword + '–' + p.maxPassword + ' 个字符');
  regPolicy = p;
  renderRegisterPolicy();
  return p;
}

/** enabled / hint / 占位文案 / 分段按钮置灰，一次画完（不隐藏按钮，避免玩家以为功能没了）。 */
function renderRegisterPolicy() {
  const seg = $('#seg-reg');
  if (seg) {
    seg.classList.toggle('off', !regPolicy.enabled);
    seg.setAttribute('aria-disabled', regPolicy.enabled ? 'false' : 'true');
    seg.title = regPolicy.enabled ? '' : regPolicy.closedMessage;
  }
  const acc = $('#in-account');
  if (acc) {
    acc.setAttribute('maxlength', String(regPolicy.maxAccount));
    acc.placeholder = '请输入账号（' + regPolicy.minAccount + '–' + regPolicy.maxAccount + ' 位）';
  }
  const pw = $('#in-password');
  if (pw) pw.placeholder = regPolicy.minPassword + '–' + regPolicy.maxPassword + ' 个字符';
  const cf = $('#in-confirm');
  if (cf) cf.placeholder = '请再次输入密码（' + regPolicy.minPassword + '–' + regPolicy.maxPassword + ' 个字符）';

  const hint = $('#err-register-hint');
  if (hint) {
    const text = regPolicy.enabled ? regPolicy.hint : regPolicy.closedMessage;
    hint.textContent = text || '';
    hint.classList.toggle('on', !!text);
    hint.classList.toggle('hidden', !text);
  }
}

/** 注册账号校验：null = 通过。文案带配置里的具体范围。 */
function accountError(account) {
  const a = String(account || '').trim();
  if (a.length === 0) return '请填写账号';
  if (a.indexOf('?') >= 0) return '账号不能包含 ?（会破坏启动票据）';
  if (!ACCOUNT_RE.test(a)) return regPolicy.accountMessage;
  if (a.length < regPolicy.minAccount || a.length > regPolicy.maxAccount) return regPolicy.accountMessage;
  return '';
}

function pwLengthError(pw) {
  const n = Array.from(pw || '').length;
  if (n === 0) return '请先输入密码';
  // 越界只回配置里那句（如「密码需 8–64 个字符」），实际位数写在日志里，不塞进提示
  if (n < regPolicy.minPassword || n > regPolicy.maxPassword) return regPolicy.passwordMessage;
  return '';
}

/** 服务端返回的口令类错误：直接透传同一句，不再套「未知错误」。 */
function serverMessage(msg, fallback) {
  const text = String(msg || '');
  if (/密码须为\s*6\s*至\s*64\s*个字符/.test(text)) return '密码须为6至64个字符';
  if (/invalid_password/.test(text)) return '密码须为6至64个字符';
  return text || fallback;
}

/** 字段下方的红字（不占位、不抖动布局）。 */
function setFieldError(input, message) {
  if (!input) return;
  const box = input.parentElement && input.parentElement.querySelector('.fld-err');
  const field = input.parentElement;
  input.classList.toggle('bad', !!message);
  if (field) field.classList.toggle('has-err', !!message);
  if (!box) return;
  box.textContent = message || '';
  box.classList.toggle('on', !!message);
}

/* ---------------- 宿主调用 ---------------- */
function call(cmd, args = {}, timeout = 20000) {
  return new Promise((resolve, reject) => {
    const id = ++seq;
    pending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, cmd, args });
    setTimeout(() => {
      if (pending.has(id)) {
        pending.delete(id);
        reject(new Error('宿主无响应：' + cmd));
      }
    }, timeout);
  });
}

window.chrome.webview.addEventListener('message', (ev) => {
  const msg = ev.data;
  if (!msg || typeof msg !== 'object') return;

  const rawId = msg.id;
  const key = typeof rawId === 'string' && /^\d+$/.test(rawId) ? Number(rawId) : rawId;
  if (key !== undefined && key !== '' && pending.has(key)) {
    const p = pending.get(key);
    pending.delete(key);
    if (msg.ok) p.resolve(msg.data);
    else p.reject(new Error(msg.error || '未知错误'));
    return;
  }

  // 宿主主动推的事件
  if (msg.event === 'probe') {
    setStatus(msg.text, msg.state);
    if (typeof msg.remaining === 'number') setLampServer(msg.ok ? 'ok' : 'wait', msg.ok ? '服务端已就绪' : '服务端启动中');
  } else if (msg.event === 'lamp') {
    setLamp(msg.lamp, msg.cls, msg.text);
  } else if (msg.event === 'log') {
    appendLog(msg.line, msg.level);
  } else if (msg.event === 'status') {
    setStatus(msg.text, msg.state);
  } else if (msg.event === 'game') {
    setLamp('game', msg.running ? 'ok' : '', msg.running ? '游戏运行中' : '游戏未运行');
  }
});

/* ---------------- 提示 / 状态 ---------------- */
function toast(text, cls = '', ms = 3200) {
  const el = document.createElement('div');
  el.className = 'toast ' + cls;
  el.textContent = text;
  $('#toasts').appendChild(el);
  setTimeout(() => {
    el.style.transition = 'opacity .25s ease, transform .25s ease';
    el.style.opacity = '0';
    el.style.transform = 'translateY(8px)';
    setTimeout(() => el.remove(), 260);
  }, ms);
}

let statusTimer = 0;
function setStatus(text, cls = '') {
  const el = $('#status-line');
  el.textContent = text;
  el.className = 'status ' + cls;
  // v1.19：警告/错误浮标 8 秒后自动回落成空闲文案（纯文本替换，不改变任何块的位置）
  clearTimeout(statusTimer);
  if (cls === 'warn' || cls === 'err') {
    statusTimer = setTimeout(() => {
      el.className = 'status ok';
      el.textContent = '服务端已就绪，可以登录';
    }, 8000);
  }
}

function setLamp(name, cls, text) {
  const el = $('#lamp-' + name);
  if (!el) return;
  el.classList.remove('ok', 'wait', 'bad');
  if (cls) el.classList.add(cls);
  if (text) el.querySelector('.lamp-t').textContent = text;
}

function appendLog(line, level = '') {
  const box = $('#log-pane');
  if (!box) return;
  const row = document.createElement('div');
  const t = new Date().toLocaleTimeString('zh-CN', { hour12: false });
  row.innerHTML = '<span class="t">[' + t + ']</span> ';
  const span = document.createElement('span');
  if (level) span.className = level;
  span.textContent = line;
  row.appendChild(span);
  box.appendChild(row);
  box.scrollTop = box.scrollHeight;
  while (box.childElementCount > 400) box.removeChild(box.firstChild);
}

/* ---------------- 品牌 / 公告渲染 ---------------- */
const TAG_CLASS = { '公告': '', '更新': 't-update', '指南': 't-guide', '说明': 't-note' };

function renderBrand(b) {
  brand = b || {};
  const title = brand.title || '再战魔界 · S5A9 登录器';
  document.title = title;
  $('#tb-title').textContent = title;

  if (brand.logoText) $('#logo-mark').textContent = brand.logoText;
  if (brand.logoImage) {
    const img = $('#logo-img');
    img.src = brand.logoImage;
    img.classList.remove('hidden');
    $('#logo-mark').classList.add('hidden');
  }
  if (brand.logoSub) $('#logo-cn').textContent = brand.logoSub;
  if (brand.capsule) $('#capsule-text').textContent = brand.capsule;
  if (brand.cardTitle) $('#card-title').textContent = brand.cardTitle;
  if (brand.cardSubtitle) $('#card-subtitle').textContent = brand.cardSubtitle;
  if (brand.cardTagline) $('#card-tagline').textContent = brand.cardTagline;

  if (brand.background) { $('#bg-alt').src = brand.background; }
  if (brand.backgroundDark) { $('#bg-main').src = brand.backgroundDark; }
  if (brand.backgroundLight) { $('#bg-alt').src = brand.backgroundLight; }

  if (brand.theme) applyTheme(brand.theme, false);

  renderNotices('all');
}

function renderNotices(tab) {
  const list = $('#notice-list');
  list.innerHTML = '';
  const items = (brand && brand.announcements) || [];
  const filtered = tab === 'all' ? items : items.filter((it) => {
    const t = it.type || '公告';
    if (tab === 'update') return t === '更新';
    if (tab === 'guide') return t === '指南' || t === '说明';
    return true;
  });
  const rows = filtered.length ? filtered : items.slice(0, 3);
  rows.forEach((it) => {
    const li = document.createElement('li');
    const tag = document.createElement('span');
    const type = it.type || '公告';
    tag.className = 'n-tag ' + (TAG_CLASS[type] || '');
    tag.textContent = type;
    const t = document.createElement('span');
    t.className = 'n-title';
    t.textContent = it.title || '';
    t.title = it.title || '';
    const d = document.createElement('span');
    d.className = 'n-date';
    d.textContent = it.date || '';
    li.append(tag, t, d);
    list.appendChild(li);
  });
}

/* ---------------- 壁纸（v1.14：关 → 品牌图 → 深渊 → 羊皮卷 → 裂谷） ---------------- */
let wallList = [];
let wallBadge = "";

/* 清单：img/wallpaper/wallpaper.json（可以缺；缺了回退双主题大图，不白屏） */
async function loadWallpaperManifest() {
  try {
    const res = await fetch('img/wallpaper/wallpaper.json', { cache: 'no-store' });
    if (!res.ok) throw new Error('HTTP ' + res.status);
    const j = await res.json();
    wallBadge = typeof j.badge === 'string' ? j.badge : '';
    const raw = Array.isArray(j.items) ? j.items : [];
    wallList = raw.map((it) => {
      const file = typeof it.file === 'string' ? it.file : '';
      return {
        file,
        base: file.split('/').pop(),
        title: it.title || file.split('/').pop() || '',
        tag: it.tag || '',
        mode: it.mode === 'contain' ? 'contain' : 'cover',
        lightDefault: it.lightDefault === true,
        // v1.20：只留 focus —— 它只决定壁纸层的 background-position-x，
        // 原来的 safe(left/right) 会把整个布局左右镜像，已彻底删除。
        focus: it.focus === 'left' || it.focus === 'right' ? it.focus : 'center',
      };
    }).filter((x) => x.file);
  } catch (e) {
    wallList = [];
    wallBadge = '';
    console.warn('wallpaper.json 不可用，回退内置双主题大图：', e && e.message);
  }
  if (wallBadge) { const v = $('#verline'); if (v) v.textContent = wallBadge; }
  renderStrip();
  return wallList;
}

function wallEntry(name) {
  if (!name) return null;
  return wallList.find((w) => w.file === name || w.base === name) || null;
}

function renderStrip() {
  const track = $('#strip-track');
  const strip = $('#strip');
  const btn = $('#btn-wall');
  if (!track || !strip) return;
  track.innerHTML = '';
  if (!wallList.length) {
    strip.classList.add('hidden');
    if (btn) { btn.disabled = true; btn.title = '未找到壁纸清单（ui/img/wallpaper/wallpaper.json）'; }
    return;
  }
  strip.classList.remove('hidden');
  wallList.forEach((w, i) => {
    const b = document.createElement('button');
    b.className = 'thumb';
    b.dataset.idx = String(i);
    b.title = w.title + (w.tag ? ' · ' + w.tag : '') + '（' + w.file + '）';
    const img = document.createElement('img');
    img.src = 'img/' + w.file;
    img.alt = w.title;
    img.loading = 'lazy';
    const cap = document.createElement('span');
    cap.className = 'th-cap';
    cap.textContent = w.title;
    b.appendChild(img);
    b.appendChild(cap);
    b.onclick = () => applyWallpaper(true, w.file);
    track.appendChild(b);
  });
  const prev = $('#strip-prev');
  const next = $('#strip-next');
  if (prev) prev.onclick = () => { track.scrollLeft -= 240; };
  if (next) next.onclick = () => { track.scrollLeft += 240; };
  track.onwheel = (e) => {
    if (Math.abs(e.deltaY) > Math.abs(e.deltaX)) { track.scrollLeft += e.deltaY; e.preventDefault(); }
  };
  // 箭头按"真的装不下"来显示：清单超过 8 张或内容宽于可视宽
  requestAnimationFrame(() => {
    const over = wallList.length > 8 || track.scrollWidth > track.clientWidth + 4;
    strip.classList.toggle('has-nav', over);
    if (over) track.scrollLeft = 0;
  });
}

function markStrip(entry) {
  const track = $('#strip-track');
  if (!track) return;
  for (const el of track.children) {
    const i = Number(el.dataset.idx);
    el.classList.toggle('on', !!entry && wallList[i] === entry);
  }
}

function applyWallpaper(on, name, persist = true) {
  let entry = wallEntry(name);
  if (!entry && on && wallList.length) entry = wallList[0];
  const isOn = !!on && !!entry;
  app.classList.toggle('wall-on', isOn);
  if (isOn) {
    const src = 'img/' + entry.file;
    // v1.18：壁纸层是 background-image 的 div —— 渲染尺寸由 CSS 控制
    //（高度撑满 / 横向裁切 / 上限 1080px = 源图原生高度，永不放大），这里不再走 <img> + object-fit。
    const wall = $('#bg-wall');
    if (wall) {
      const bg = 'url("' + src + '")';
      if (wall.style.backgroundImage !== bg) wall.style.backgroundImage = bg;
      // v1.20：布局固定（登录卡永远在右列），换壁纸只换图 + 按 focus 横移取景，
      //   绝不加任何镜像/换边 class。
      //   focus=right → 显示画面左侧，把人物推到远离右侧登录卡的一边（position-x: left）
      //   focus=left  → 显示画面右侧（position-x: right）；center → center
      //   纵向由 CSS 固定 top（多出来的高度落在底部，被壁纸条压住）。
      wall.style.backgroundPositionX =
        entry.focus === 'right' ? 'left' : entry.focus === 'left' ? 'right' : 'center';
    }
  }
  const btn = $('#btn-wall');
  if (btn) {
    btn.classList.toggle('on', isOn);
    btn.title = isOn
      ? '折叠/展开壁纸条：当前「' + entry.title + '」（' + entry.file + '）'
      : '折叠/展开壁纸条：当前关闭';
  }
  const label = $('#wall-label');
  if (label) label.textContent = isOn ? entry.title : '壁纸关';
  markStrip(isOn ? entry : null);
  if (state) { state.wallpaperOn = isOn; state.wallpaperName = isOn ? entry.base : ''; }
  if (persist) call('setWallpaper', { on: isOn, name: isOn ? entry.base : '' }).catch(() => {});
}

function toggleStrip() {
  const hidden = app.classList.toggle('strip-off');
  const btn = $('#btn-wall');
  if (btn) btn.classList.toggle('on', !hidden);
}

/* ---------------- 主题 ---------------- */
function applyTheme(theme, persist = true) {
  const t = theme === 'light' ? 'light' : 'dark';
  app.classList.toggle('theme-light', t === 'light');
  app.classList.toggle('theme-dark', t === 'dark');
  $$('#set-theme .seg-btn').forEach((b) => b.classList.toggle('active', b.dataset.theme === t));
  if (state) state.theme = t;
  if (persist) call('setTheme', { theme: t }).catch(() => {});
}

/* ---------------- 状态灯 / 首屏 ---------------- */
function applyState(s) {
  state = s;
  // v2.1.1：注册策略（enabled / 账号与口令范围 / hint）随状态一起落地
  if (s && s.register) applyRegisterPolicy(s.register);
  if (s.account) $('#in-account').value = s.account;
  if (s.password) $('#in-password').value = s.password;
  $('#chk-account').checked = !!s.rememberAccount;
  $('#chk-password').checked = !!s.rememberPassword;

  if (s.theme) applyTheme(s.theme, false);
  // 浅色主题且用户没选过壁纸时，用清单里标了 lightDefault 的那张（v1.19）
  let wallName = s.wallpaperName;
  if (!wallName && (s.theme || 'dark') === 'light') {
    const ld = wallList.find((w) => w.lightDefault);
    if (ld) wallName = ld.file;
  }
  applyWallpaper(s.wallpaperOn !== false, wallName, false);

  setLamp('client', s.clientOk ? 'ok' : 'bad', s.clientOk ? '客户端 已就绪' : '客户端 未就绪');
  setLamp('game', s.gameRunning ? 'ok' : '', s.gameRunning ? '游戏运行中' : '游戏未运行');
  setLamp('server', s.serverOk ? 'ok' : 'wait', s.serverOk ? '服务端已就绪' : '服务端启动中');

  $('#in-account').placeholder = '请输入账号';
  // v2.1.0：设置里只留「客户端目录 + 主题」；host / 端口不再有界面入口（编译期烘死，底层 State 仍保留）
  $('#set-dir').value = s.clientDir || '';
/* #if !PUBLIC */
  if ($('#set-token')) $('#set-token').value = s.registerToken || '';
/* #endif */
}

/* ---------------- 登录 / 注册 ---------------- */
function switchMode(next) {
  mode = next;
  $$('#auth-seg .seg-btn').forEach((b) => b.classList.toggle('active', b.dataset.mode === next));
  const isReg = next === 'register';
  $$('.only-register').forEach((el) => el.classList.toggle('hidden', !isReg));
  $('#btn-main-text').textContent = isReg ? '注册账号' : '登录游戏';
  $('#lnk-register').textContent = isReg ? '已有账号' : '注册账号';
  setStatus(isReg
    ? '注册后即可用新账号登录（账号 ' + regPolicy.minAccount + '–' + regPolicy.maxAccount
      + ' 位，密码 ' + regPolicy.minPassword + '–' + regPolicy.maxPassword + ' 个字符，本机 24 小时内有注册上限）'
    : '输入账号密码后点击登录，将直接拉起游戏客户端', '');
  // 切面板时清掉上一块的红字，避免残留误导
  setFieldError($('#in-password'), '');
  setFieldError($('#in-confirm'), '');
}

async function doLogin() {
  if (busy) return;
  const account = $('#in-account').value.trim();
  const password = $('#in-password').value;
  if (!account) { setStatus('请先输入账号', 'err'); toast('请先输入账号', 'err'); return; }
  if (!password) { setStatus('请先输入密码', 'err'); toast('请先输入密码', 'err'); return; }

  busy = true;
  const btn = $('#btn-main');
  btn.disabled = true; btn.classList.add('busy');
  setStatus('正在校验口令并拉起客户端…', '');
  appendLog('登录：账号 ' + account + '（密码不回显、不入日志）');
  try {
    const r = await call('login', { account, password }, 40000);
    if (r.ok) {
      setStatus('已拉起客户端：' + (r.message || ''), 'ok');
      appendLog('启动成功：' + (r.message || ''), 'o');
      appendLog('票据（打码）：' + (r.ticketMasked || ''), '');
      setLamp('game', 'ok', '游戏运行中');
      toast('已启动游戏客户端', 'ok');
      if (r.warning) { setStatus(r.warning, 'warn'); toast(r.warning, 'warn', 7000); }
    } else {
      setStatus(r.message || '启动失败', 'err');
      appendLog('启动失败：' + (r.message || ''), 'e');
      toast(r.message || '启动失败', 'err', 4200);
    }
  } catch (e) {
    setStatus(e.message, 'err');
    appendLog('错误：' + e.message, 'e');
    toast(e.message, 'err', 4200);
  } finally {
    busy = false;
    btn.disabled = false; btn.classList.remove('busy');
  }
  refreshRuntime();
}

async function doRegister() {
  if (busy) return;
  if (!regPolicy.enabled) { toast(regPolicy.closedMessage, 'err', 4600); return; }
  const account = $('#in-account').value.trim();
  const password = $('#in-password').value;
  const confirm = $('#in-confirm').value;
  const pwErr = pwLengthError(password);
  setFieldError($('#in-password'), pwErr);
  if (!account) { setStatus('请先输入账号', 'err'); return; }
  const accErr = accountError(account);
  if (accErr) {
    setStatus(accErr, 'err');
    toast(accErr, 'err');
    appendLog('注册：账号不合规（' + accErr + '），未提交请求', 'e');
    return;
  }
  if (pwErr) {
    // 前置拦截：不足/超长都不发请求，把焦点放回口令框
    setStatus(pwErr, 'err');
    toast(pwErr, 'err');
    $('#in-password').focus();
    appendLog('注册：口令长度不合规（' + Array.from(password).length + ' 个字符），未提交请求', 'e');
    return;
  }
  if (password !== confirm) { setStatus('两次输入的密码不一致', 'err'); toast('两次输入的密码不一致', 'err'); return; }

  busy = true;
  const btn = $('#btn-main');
  btn.disabled = true; btn.classList.add('busy');
  setStatus('正在提交注册…', '');
  appendLog('注册：账号 ' + account);
  try {
    const r = await call('register', { account, password, confirm }, 40000);
    if (r.ok) {
      setStatus(r.message || '注册成功', 'ok');
      appendLog('注册成功：' + (r.message || ''), 'o');
      toast(r.message || '注册成功', 'ok', 4200);
      switchMode('login');
      $('#in-password').value = '';
      $('#in-confirm').value = '';
    } else {
      const m = serverMessage(r.message, '注册失败');
      setStatus(m, 'err');
      appendLog('注册失败：' + m, 'e');
      toast(m, 'err', 4600);
    }
  } catch (e) {
    const m = serverMessage(e.message, '注册失败');
    setStatus(m, 'err');
    appendLog('错误：' + m, 'e');
    toast(m, 'err', 4600);
  } finally {
    busy = false;
    btn.disabled = false; btn.classList.remove('busy');
  }
}

/* #if !PUBLIC */
/* ---------------- 连接测试（仅内部调试版） ---------------- */
async function doTestConnections() {
  setStatus('正在探测四个端口…', '');
  appendLog('开始四端口探测…');
  try {
    const r = await call('testConnections', {}, 30000);
    const box = $('#conn-list');
    box.innerHTML = '';
    let okCount = 0;
    r.items.forEach((it) => {
      if (it.ok) okCount++;
      const row = document.createElement('div');
      row.className = 'crow ' + (it.ok ? 'ok' : 'bad');
      row.innerHTML =
        '<span class="cdot"></span><span class="cname">' + it.name + ' ' + it.host + ':' + it.port + '</span>' +
        '<span class="cms">' + (it.ok ? it.ms + ' ms' : (it.detail || '不通')) + '</span>';
      box.appendChild(row);
      appendLog(it.name + ' ' + it.host + ':' + it.port + ' → ' + (it.ok ? '通 ' + it.ms + 'ms' : '不通 ' + (it.detail || '')), it.ok ? 'o' : 'e');
    });
    const allOk = okCount === r.items.length;
    setStatus('连接测试：' + okCount + '/' + r.items.length + ' 通', allOk ? 'ok' : 'err');
    setLamp('server', r.items[0].ok || r.items[2].ok ? 'ok' : 'bad', r.items[0].ok || r.items[2].ok ? '服务端已就绪' : '服务端未就绪');
    toast('连接测试：' + okCount + '/' + r.items.length + ' 通', allOk ? 'ok' : 'err');
  } catch (e) {
    setStatus(e.message, 'err');
    appendLog('探测失败：' + e.message, 'e');
  }
}
/* #endif */

/* ---------------- 运行状态（v2.1.0：四行实时值，数据只用 probeServer / getState） ---------------- */
function rtPut(sel, text, cls) {
  const el = $(sel);
  if (!el) return;
  el.textContent = text;
  el.className = 'rt-v' + (cls ? ' ' + cls : '');
}

async function refreshRuntime() {
  const s = state || {};
  // 1) 服务端：频道 15100 / 游戏 15101 的可达性与延迟（数据来自现有的 probeServer）
  try {
    const r = await call('probeServer', { timeoutMs: 2600 }, 12000);
    const ph = (ok, ms) => (ok && typeof ms === 'number' && ms >= 0 ? ms + ' ms' : '不通');
    rtPut('#rt-server',
      '频道 ' + ph(r.chanOk, r.chanMs) + ' · 游戏 ' + ph(r.gameOk, r.gameMs),
      r.chanOk && r.gameOk ? 'ok' : 'bad');
  } catch (e) {
    rtPut('#rt-server', '探测失败：' + e.message, 'bad');
  }
  // 2) 客户端进程
  const pids = s.clientPids || [];
  if (pids.length) rtPut('#rt-client', 'ARAD pid ' + pids.join(','), 'ok');
  else if (s.gameRunning) rtPut('#rt-client', '运行中（pid 未知）', 'ok');
  else rtPut('#rt-client', '未运行', '');
  // 3) 当前账号（是否在线 / 上次登录结果）
  const ll = s.lastLogin || null;
  if (ll && ll.account) {
    rtPut('#rt-account', ll.account + ' · ' + (ll.ok ? '已登录' : '失败') + ' · ' + (ll.at || ''), ll.ok ? 'ok' : 'bad');
  } else if (s.account) {
    rtPut('#rt-account', s.account + ' · 未登录', '');
  } else {
    rtPut('#rt-account', '未登录', '');
  }
  // 4) 票据代际（拿不到就显示 —）
  const tk = (ll && ll.ticketMasked) ? ll.ticketMasked : '';
  rtPut('#rt-ticket', tk || '—', '');
}

/* ---------------- 插件目录（v2.1.0：插件 DLL 与 ARAD.exe 同层，靠 ijl15 + GameNative.ini 注入） ---------------- */
function escHtml(s) {
  return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => (
    { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]
  ));
}

function fmtBytes(n) {
  if (typeof n !== 'number') return '—';
  if (n < 1024) return n + ' B';
  if (n < 1024 * 1024) return (n / 1024).toFixed(1) + ' KB';
  return (n / 1024 / 1024).toFixed(2) + ' MB';
}

async function renderPlugins() {
  try {
    const r = await call('getPlugins', {}, 12000);
    const dirEl = $('#pl-dir');
    if (dirEl) {
      dirEl.textContent = r.dirOk ? r.dir : (r.dir || '未设置客户端目录');
      dirEl.className = 'rt-v' + (r.dirOk ? '' : ' bad');
      dirEl.title = r.dir || '';
    }
    const injText = '插件注入：' + (r.injectText || '未配置') + (r.iniFound ? '' : '（无 GameNative.ini）');
    const inj = $('#pl-inject');
    if (inj) {
      inj.textContent = injText;
      inj.className = 'rt-v' + (r.inject === 'on' ? ' ok' : (r.inject === 'off' ? ' bad' : ''));
    }
    rtPut('#rt-inject', injText, r.inject === 'on' ? 'ok' : (r.inject === 'off' ? 'bad' : ''));

    const list = $('#pl-list');
    if (!list) return;
    const items = r.items || [];
    list.innerHTML = '';
    if (!items.length) {
      const empty = document.createElement('div');
      empty.className = 'pl-empty';
      empty.textContent = r.dirOk
        ? '未检测到插件（把插件 DLL 放到客户端根目录即可）'
        : '客户端目录未设置，请先在设置里选择客户端目录';
      list.appendChild(empty);
      return;
    }
    items.forEach((it) => {
      const row = document.createElement('div');
      row.className = 'pl-item';
      row.innerHTML =
        '<span class="pl-n" title="' + escHtml(it.name) + '">' + escHtml(it.name) + '</span>' +
        '<span class="pl-s">' + fmtBytes(it.size) + '</span>' +
        '<span class="pl-v">' + escHtml(it.version || '—') + '</span>' +
        '<span class="pl-t">' + escHtml(it.mtime || '') + '</span>';
      list.appendChild(row);
    });
  } catch (e) {
    const list = $('#pl-list');
    if (list) list.innerHTML = '<div class="pl-empty">读取插件失败：' + escHtml(e.message) + '</div>';
  }
}

/* ---------------- 客户端检查 ---------------- */
async function doCheckClient() {
  setStatus('正在校验客户端完整性（sha256）…', '');
  appendLog('开始校验客户端完整性…');
  try {
    const r = await call('checkClient', {}, 120000);
    setStatus(r.message, r.ok ? 'ok' : 'err');
    appendLog(r.message, r.ok ? 'o' : 'e');
    (r.lines || []).forEach((l) => appendLog('  ' + l));
    setLamp('client', r.ok ? 'ok' : 'bad', r.ok ? '客户端 已就绪' : '客户端 未就绪');
    toast(r.message, r.ok ? 'ok' : 'err', 4200);
  } catch (e) {
    setStatus(e.message, 'err');
    appendLog('校验失败：' + e.message, 'e');
  }
}

/* ---------------- 设置 ---------------- */
function openSettings() {
  if (!state) return;
  $('#set-dir').value = state.clientDir || '';
/* #if !PUBLIC */
  if ($('#set-token')) $('#set-token').value = state.registerToken || '';
/* #endif */
  $$('#set-theme .seg-btn').forEach((b) => b.classList.toggle('active', (b.dataset.theme === 'light') === (state.theme === 'light')));
  $('#settings-mask').classList.remove('hidden');
}

function closeSettings() { $('#settings-mask').classList.add('hidden'); }

async function saveSettings() {
  // v2.1.0：只提交客户端目录（+ 调试版的设置项）；host / 端口 / 底部说明不再由前端下发。
  const patch = {
    clientDir: $('#set-dir').value.trim(),
/* #if !PUBLIC */
    registerToken: $('#set-token').value.trim(),
/* #endif */
  };
  try {
    const s = await call('saveConfig', patch, 20000);
    applyState(s);
    closeSettings();
    toast('设置已保存', 'ok');
    appendLog('设置已保存：客户端目录=' + (patch.clientDir || '（未指定）'));
  } catch (e) {
    toast(e.message, 'err');
    appendLog('保存失败：' + e.message, 'e');
  }
}

/* #if !PUBLIC */
/* ---------------- GM 服务器设置弹窗（仅内部调试版） ---------------- */
function gmUrlFrom(host, port) { return 'https://' + host + ':' + port + '/gm/'; }

function refreshGmUrl() {
  const host = $('#gm-host').value.trim() || '127.0.0.1';
  const port = parseInt($('#gm-port').value, 10) || 23103;
  $('#gm-url').value = gmUrlFrom(host, port);
}

function setGmResult(text, cls) {
  const el = $('#gm-result');
  el.textContent = text;
  el.className = 'gm-result ' + (cls || '');
}

function openGmSettings() {
  if (!state) return;
  $('#gm-host').value = state.host;
  $('#gm-chan').value = state.channelPort;
  $('#gm-game').value = state.gamePort;
  $('#gm-port').value = state.gmPort;
  $('#gm-web').value = state.webPort;
  $('#gm-token').value = state.registerToken || '';
  refreshGmUrl();
  setGmResult('未测试', '');
  $('#gm-mask').classList.remove('hidden');
}

function closeGmSettings() { $('#gm-mask').classList.add('hidden'); }
/* #endif */

// ---------------------------------------------------------------- v1.13 改密
function openChangePw() {
  $('#cpw-account').value = ($('#in-account').value || (state && state.account) || '').trim();
  $('#cpw-old').value = ''; $('#cpw-new').value = ''; $('#cpw-confirm').value = '';
  const r = $('#cpw-result');
  r.className = 'hint';
  r.textContent = '服务端会先校验旧密码（23103 原生握手），再读 revision 提交；全部走 HTTPS + 证书指纹校验。';
  $('#cpw-mask').classList.remove('hidden');
  $('#cpw-old').focus();
}

function closeChangePw() { $('#cpw-mask').classList.add('hidden'); }

async function submitChangePw() {
  const account = $('#cpw-account').value.trim();
  const oldPw = $('#cpw-old').value;
  const pw = $('#cpw-new').value;
  const confirm = $('#cpw-confirm').value;
  const r = $('#cpw-result');
  const bad = (t) => { r.className = 'hint bad'; r.textContent = t; setStatus(t, 'err'); };
  if (!account) return bad('请填写账号');
  if (!oldPw) return bad('请填写旧密码');
  const pwErr = pwLengthError(pw);
  if (pwErr) return bad(pwErr);
  if (pw !== confirm) return bad('两次输入的新密码不一致');
  if (pw === oldPw) return bad('新密码和旧密码一样，改密没有意义');
  r.className = 'hint'; r.textContent = '正在提交改密…';
  try {
    const res = await call('changePassword', { account, oldPassword: oldPw, password: pw, confirm }, 40000);
    r.className = 'hint ok';
    r.textContent = res.message || '改密成功';
    setStatus(res.message || '改密成功', 'ok');
    toast(res.message || '改密成功', 'ok');
    appendLog('改密成功：' + account);
    closeChangePw();
  } catch (e) {
    bad(e.message || '改密失败');
    appendLog('改密失败：' + (e.message || ''), 'e');
  }
}

/* #if !PUBLIC */
async function saveGmSettings() {
  const patch = {
    host: $('#gm-host').value.trim(),
    channelPort: parseInt($('#gm-chan').value, 10) || 15100,
    gamePort: parseInt($('#gm-game').value, 10) || 15101,
    gmPort: parseInt($('#gm-port').value, 10) || 23103,
    webPort: parseInt($('#gm-web').value, 10) || 15104,
    registerToken: $('#gm-token').value.trim(),
  };
  try {
    const s = await call('saveConfig', patch, 20000);
    applyState(s);
    closeGmSettings();
    toast('GM 设置已保存', 'ok');
    appendLog('GM 设置已保存：' + patch.host + ' / 频道 ' + patch.channelPort + ' / GM ' + patch.gmPort + ' / Web ' + patch.webPort);
  } catch (e) {
    toast(e.message, 'err');
    appendLog('GM 设置保存失败：' + e.message, 'e');
  }
}

async function testFromGmSettings() {
  setGmResult('正在探测…', '');
  try {
    const r = await call('testConnections', {}, 30000);
    const items = r.items || [];
    const okCount = items.filter((x) => x.ok).length;
    setGmResult(items.map((it) => it.name + (it.ok ? ' ✔ ' + it.ms + 'ms' : ' ✘')).join(' · ') + '（' + okCount + '/4）',
      okCount >= 2 ? 'ok' : 'bad');
  } catch (e) {
    setGmResult('失败：' + e.message, 'bad');
  }
}
/* #endif */

/* ---------------- 无边框窗口：拖动 / 缩放 ---------------- */
function bindWindowChrome() {
  $('#btn-min').onclick = () => call('window', { action: 'minimize' }).catch(() => {});
  $('#btn-max').onclick = () => call('window', { action: 'toggleMax' }).catch(() => {});
  $('#btn-close').onclick = () => call('window', { action: 'close' }).catch(() => {});
  $('#btn-settings').onclick = openSettings;
  $('#btn-close-settings').onclick = closeSettings;
  $('#btn-settings-cancel').onclick = closeSettings;

  // 拖动：标题栏区域按下 → 宿主走原生 WM_NCLBUTTONDOWN/HTCAPTION
  const tb = $('#titlebar');
  tb.addEventListener('mousedown', (e) => {
    if (e.button !== 0) return;
    if (e.target.closest('.wb')) return;
    call('window', { action: 'drag' }).catch(() => {});
  });
  tb.addEventListener('dblclick', (e) => {
    if (e.target.closest('.wb')) return;
    call('window', { action: 'toggleMax' }).catch(() => {});
  });

  // 四边/四角缩放：JS 上报屏幕坐标，宿主按 delta 改窗口尺寸
  let resizing = null;
  $$('.edge').forEach((edge) => {
    edge.addEventListener('mousedown', (e) => {
      if (e.button !== 0) return;
      e.preventDefault();
      resizing = edge.dataset.edge;
      call('window', { action: 'resizeStart', edge: resizing, x: e.screenX, y: e.screenY }).catch(() => {});
    });
  });
  window.addEventListener('mousemove', (e) => {
    if (!resizing) return;
    call('window', { action: 'resizeMove', edge: resizing, x: e.screenX, y: e.screenY }).catch(() => {});
  });
  window.addEventListener('mouseup', () => {
    if (!resizing) return;
    resizing = null;
    call('window', { action: 'resizeEnd' }).catch(() => {});
  });
}

/* ---------------- 事件绑定 ---------------- */
function bindUi() {
  $$('#info-tabs .tab').forEach((b) => {
    b.onclick = () => {
      $$('#info-tabs .tab').forEach((x) => x.classList.toggle('active', x === b));
      renderNotices(b.dataset.tab);
    };
  });

  $$('.lc-tab').forEach((b) => {
    b.onclick = () => {
      $$('.lc-tab').forEach((x) => x.classList.toggle('active', x === b));
      $$('.pane').forEach((p) => p.classList.toggle('hidden', p.dataset.pane !== b.dataset.pane));
    };
  });

  $$('#auth-seg .seg-btn').forEach((b) => {
    b.onclick = () => {
      // v2.1.1：服主关了自助注册 → 置灰不可切，点了只弹一行提示，绝不发注册请求
      if (b.dataset.mode === 'register' && !regPolicy.enabled) {
        toast(regPolicy.closedMessage, 'err', 4600);
        return;
      }
      switchMode(b.dataset.mode);
    };
  });
  $('#lnk-register').onclick = () => {
    if (mode !== 'register' && !regPolicy.enabled) {
      toast(regPolicy.closedMessage, 'err', 4600);
      return;
    }
    switchMode(mode === 'register' ? 'login' : 'register');
  };

  $('#btn-eye').onclick = () => {
    const pw = $('#in-password');
    const shown = pw.type === 'text';
    pw.type = shown ? 'password' : 'text';
    $('#btn-eye').textContent = shown ? '显示' : '隐藏';
  };

  $('#btn-main').onclick = () => (mode === 'register' ? doRegister() : doLogin());
  // 注册面板：边输边判口令长度（登录不校验长度，老账号不该被这里误伤）
  const livePwCheck = () => {
    if (mode !== 'register') { setFieldError($('#in-password'), ''); return; }
    setFieldError($('#in-password'), pwLengthError($('#in-password').value));
  };
  $('#in-password').addEventListener('input', livePwCheck);
  $('#in-confirm').addEventListener('input', () => {
    if (mode !== 'register') return;
    const bad = $('#in-password').value !== $('#in-confirm').value;
    setFieldError($('#in-confirm'), bad && $('#in-confirm').value ? '两次输入的密码不一致' : '');
  });
  $('#in-password').addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#btn-main').click(); });
  $('#in-confirm').addEventListener('keydown', (e) => { if (e.key === 'Enter') $('#btn-main').click(); });

  const remember = () => call('remember', {
    account: $('#chk-account').checked,
    password: $('#chk-password').checked,
    accountValue: $('#in-account').value.trim(),
    passwordValue: $('#in-password').value,
  }).catch(() => {});
  $('#chk-account').onchange = remember;
  $('#chk-password').onchange = remember;

  /* #if !PUBLIC */
  $('#btn-test').onclick = doTestConnections;
  /* #endif */
  $('#btn-checkclient').onclick = doCheckClient;
  /* #if !PUBLIC */
  $('#btn-gm').onclick = () => call('openGm', {}).catch((e) => toast(e.message, 'err'));
  $('#btn-gm-set').onclick = openGmSettings;
  $('#btn-localweb').onclick = () => call('openLocalWeb', {}).catch((e) => toast(e.message, 'err'));
  /* #endif */
  $('#btn-dir').onclick = () => call('openClientDir', {}).catch((e) => toast(e.message, 'err'));
  // v2.1.0 新增两项：插件加载目录 / 运行状态
  $('#btn-plugins').onclick = () => {
    call('openPluginsDir', {}, 12000)
      .then((r) => toast('已打开插件目录：' + (r.dir || ''), 'ok', 3600))
      .catch((e) => toast(e.message, 'err', 6000));
  };
  $('#btn-runtime').onclick = () => { refreshRuntime(); renderPlugins(); toast('运行状态已刷新', 'ok', 1600); };

  /* #if !PUBLIC */
  // GM 服务器设置弹窗
  $('#btn-close-gm').onclick = closeGmSettings;
  $('#btn-gm-cancel').onclick = closeGmSettings;
  $('#btn-gm-save').onclick = saveGmSettings;
  $('#btn-gm-open').onclick = () => call('openGm', {}).catch((e) => toast(e.message, 'err'));
  $('#btn-gm-test').onclick = testFromGmSettings;
  ['#gm-host', '#gm-port'].forEach((sel) => { $(sel).addEventListener('input', refreshGmUrl); });
  $('#gm-mask').addEventListener('mousedown', (e) => {
    if (e.target === $('#gm-mask')) closeGmSettings();
  });
  /* #endif */

  // v1.13 改密弹窗
  $('#lnk-changepw').onclick = openChangePw;
  $('#btn-close-cpw').onclick = closeChangePw;
  $('#btn-cpw-cancel').onclick = closeChangePw;
  $('#btn-cpw-save').onclick = submitChangePw;
  $('#cpw-mask').addEventListener('mousedown', (e) => {
    if (e.target === $('#cpw-mask')) closeChangePw();
  });

  $('#btn-settings-save').onclick = saveSettings;
  $('#btn-pick').onclick = async () => {
    try {
      const r = await call('pickClientDir', {}, 120000);
      if (r && r.path) $('#set-dir').value = r.path;
    } catch (e) { toast(e.message, 'err'); }
  };
  $$('#set-theme .seg-btn').forEach((b) => { b.onclick = () => applyTheme(b.dataset.theme, true); });
  $('#btn-wall').onclick = toggleStrip;

  $('#settings-mask').addEventListener('mousedown', (e) => {
    if (e.target === $('#settings-mask')) closeSettings();
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') {
      closeSettings();
      closeChangePw();
/* #if !PUBLIC */
      closeGmSettings();
/* #endif */
    }
  });
}

/* ---------------- 启动 ---------------- */
async function boot() {
  bindWindowChrome();
  bindUi();
  try {
    const b = await fetch('brand.json', { cache: 'no-store' }).then((r) => (r.ok ? r.json() : null));
    renderBrand(b);
  } catch (e) {
    renderBrand(null);
  }
  await loadWallpaperManifest();
  try {
    const s = await call('getState', {}, 30000);
    applyState(s);
    setStatus('就绪：点击「登录游戏」直接拉起客户端，或先点「测试连接」', '');
    if (!s.serverOk) setLamp('server', 'wait', '服务端启动中');
  } catch (e) {
    setStatus('与宿主通信失败：' + e.message, 'err');
  }
  // 首屏自动探测一次服务端（对应参考图的「正在等待服务端就绪…」）
  try {
    const r = await call('probeServer', { timeoutMs: 8000 }, 12000);
    setLamp('server', r.ok ? 'ok' : 'wait', r.ok ? '服务端已就绪' : '服务端启动中');
    if (r.ok) setStatus('服务端已就绪，可以登录', 'ok');
  } catch (e) { /* 探测超时不打断界面 */ }
  refreshRuntime();
  renderPlugins();
}

window.addEventListener('DOMContentLoaded', boot);
