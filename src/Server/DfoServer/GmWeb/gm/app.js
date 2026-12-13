"use strict";
// S5A9 GM 工作台 · 第二批：在只读概览上接通发物品、等级/经验、金币/货币、全服公告、踢下线，
// 并补齐背包与邮箱只读视图。所有写操作先弹具体确认框，再经 gm-api-adapter.js 带 X-GM-Request: 1 + confirm:true 发送。
const $ = selector => document.querySelector(selector);
const esc = value => String(value ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const rarityNames = ["普通", "高级", "稀有", "神器", "史诗", "勇者", "传说", "神话"];

const PAGES = { overview: "角色概览", catalog: "物品资源库", wardrobe: "试衣间", inventory: "背包与装备", mailbox: "角色邮箱", quests: "任务管理", career: "职业与技能", register: "注册策略", audit: "操作记录" };
let page = "overview";
let status = null;
let accountRows = [];
let characterRows = [];
let detail = null;
let audit = null;
let autoSync = true;
let heartbeatTimer = null;
let busy = false;
let catalog = { q: "", offset: 0, size: 50, total: 0, items: [], next: -1, searched: false, loading: false };
let inventoryView = { key: "", data: null, loading: false, error: "" };
let mailboxView = { key: "", data: null, loading: false, error: "" };
let inventoryDirty = true;
let mailboxDirty = true;
// 任务页与职业页的读取视图：切角色时整体清空，写操作成功后置 dirty 再拉一次服务端。
let questView = { key: "", data: null, loading: false, error: "", q: "", category: "*", status: "*", job: "mine", page: 1, size: 50 };
let careerView = { key: "", data: null, loading: false, error: "" };
let questDirty = true;
let careerDirty = true;
let careerForm = { job: null, branch: null, awakening: null };
// 试衣间：外观栏快照 + 逐槽位候选 + 全量兜底池 + 试穿集合（槽位 → 物品）+ 纸娃娃预览结果。
// slots 以槽位号为键（0–12），每个 tag 单独检索——单页 200 条按 id 排序只会拿到帽子，其它部位会“点了没反应”。
let wardrobeView = {
  key: "", appearance: null, candidates: [], slots: {}, slotErrors: {}, slotTotals: {}, activeSlot: null, mode: "slot",
  weapons: [], worn: {}, loading: false, error: "",
  // ownedItems：角色时装栏里真实拥有的时装（服务端 ownedAvatarItems 解析过真名/部位/稀有度）；
  // recentOwned：上一次保存新写入的编号，用来高亮 2 秒，让「刚存进去的那几件」在已拥有区块里一眼可见。
  ownedItems: [], recentOwned: [],
  tryOn: {}, portrait: null, portraitError: "", layers: "", stamp: 0, savedAt: "", auditRows: []
};
let wardrobeDirty = true;
// 脸部 / 光环的「图层预览」：只读 /portrait/layers，不进 tryOn、不写库。
// { slot, itemId, loading, error, rows, notes, hit }；rows 是服务端返回的整条层清单。
let wardrobeLayerPreview = null;

// 会话与重连状态：会话剩余时间每分钟刷一次；断连时按 2s/5s/10s/30s/60s 退避重试，最长 5 分钟。
let sessionTimer = 0;
let sessionInfo = null;
let sessionRedirecting = false;
let reconnectTimer = 0;
let reconnectAttempt = 0;
const reconnectDelays = [2000, 5000, 10000, 30000, 60000];

// 表单状态在局部渲染之间保留；切换角色时按新角色重置。
const formState = {
  characterId: 0, itemId: "", itemName: "", count: "1", upgrade: "0", refine: "0", mode: "direct",
  level: "", exp: "", gold: "", currencyKey: "", currencyOp: "set", currencyAmount: "0", notice: "",
  ampAttribute: "无增幅", ampLevel: "0"
};

const number = value => Number(value || 0).toLocaleString("zh-CN");
const shortPath = value => String(value || "").split(/[\\/]/).filter(Boolean).slice(-2).join("/");
const clock = () => new Date().toLocaleTimeString("zh-CN", { hour12: false });

function toast(message, error = false) {
  const host = $("#toasts");
  if (!host) return;
  const element = document.createElement("div");
  element.className = "toast" + (error ? " error" : "");
  element.textContent = message;
  host.append(element);
  setTimeout(() => element.remove(), 6000);
}

function feedback(message, error = false) {
  const element = $("#feedback");
  if (!element) return;
  element.hidden = !message;
  element.className = "feedback " + (error ? "feedback-error" : "feedback-success");
  $("#feedbackText").textContent = message || "";
}

function reportSuccess(message, result) {
  const reply = result && typeof result === "object" && typeof result.text === "string" ? result.text : "";
  const text = reply ? message + " · 服务端：" + reply : message;
  feedback(text);
  toast(text);
}

function confirmAction(lines) {
  return window.confirm(lines.join("\n") + "\n\n确认执行？");
}

function setConnection(ok, text) {
  const badge = $("#connectionStatus");
  if (!badge) return;
  badge.classList.toggle("disconnected", !ok);
  badge.innerHTML = ok ? "<i></i> 本地服务" : "<i></i> 连接断开";
  if (text) badge.title = text;
}

function setSync(text) {
  const element = $("#syncText");
  if (element) element.textContent = text;
}

async function run(work) {
  if (busy) return;
  busy = true;
  document.body.setAttribute("aria-busy", "true");
  try {
    await work();
  } catch (error) {
    if (error.status === 401) {
      handleUnauthorized(error.message);
      return;
    }
    if (error.status === 403) setConnection(false, error.message);
    feedback(error.message, true);
    toast(error.message, true);
  } finally {
    busy = false;
    document.body.removeAttribute("aria-busy");
  }
}

async function loadStatus() {
  const value = await GmApi.status();
  status = value;
  setConnection(true, "PID " + value.pid + " · " + value.serverDirectory);
  $("#status").textContent = `本机 ${shortPath(value.serverDirectory) || "未知存档目录"} · 在线 ${value.online ?? 0} · GM 网页端口 ${value.gmWebPort}`;
  setSync(`心跳正常 · PID ${value.pid} · 频道 ${value.channelPort} / 游戏 ${value.gamePort} · ${clock()}`);
  return value;
}

function accountLabel(row) {
  const count = row.characters ? `${row.characters} 个角色` : "尚未创建角色";
  return `${row.loginName} · ${row.disabled ? "已禁用" : count}`;
}

// 上次选中的账号/角色记在 localStorage：刷新、重开标签页都回到同一个角色，避免"账号信息没了"的错觉。
const ACCOUNT_STORE = "gm100.account";
const CHARACTER_STORE = "gm100.character";

function storedValue(key) {
  try { return localStorage.getItem(key) || ""; } catch (ignored) { return ""; }
}

function storeValue(key, value) {
  try {
    if (value) localStorage.setItem(key, value);
    else localStorage.removeItem(key);
  } catch (ignored) { }
}

// 请求失败时把"哪一步失败、要不要重新登录"讲清楚，调用方决定是否继续抛。
function listLoadFailed(what, error) {
  const text = error && error.status === 401
    ? "会话已过期，请重新登录（" + what + "）"
    : (error && error.message) || ("读取" + what + "失败");
  toast(text, true);
  feedback(text, true);
  if (error && error.status === 401) handleUnauthorized(text);
  return text;
}

async function loadAccounts() {
  const select = $("#accounts");
  const previous = select.value || storedValue(ACCOUNT_STORE);
  let data;
  try {
    data = await GmApi.accounts($("#accountQuery") ? $("#accountQuery").value : "");
  } catch (error) {
    // 先把 options 留住：请求失败就重建下拉，用户看到的就是"账号列表被清空"。
    listLoadFailed("账号列表", error);
    throw error;
  }
  accountRows = data.items;
  if (!accountRows.length) {
    select.innerHTML = '<option value="">没有匹配账号</option>';
  } else {
    select.innerHTML = accountRows.map(row => `<option value="${esc(row.id)}">${esc(accountLabel(row))}</option>`).join("");
    // 优先级：上次选的（且真的有角色）→ 第一个有角色的 → 上次选的 → 第一个。
    // 以前「上次选的」排在第一位，浏览器只要记住过 0 角色账号（如 10000），试衣间就永远停在「角色 #--」。
    const stored = accountRows.find(row => String(row.id) === String(previous));
    const wanted = (stored && Number(stored.characters) > 0 ? stored : null)
      || accountRows.find(row => Number(row.characters) > 0)
      || stored
      || accountRows[0];
    select.value = String(wanted.id);
    storeValue(ACCOUNT_STORE, String(wanted.id));
  }
  await loadCharacters();
}

async function loadCharacters() {
  const account = $("#accounts").value;
  const select = $("#characters");
  const previous = select.value || storedValue(CHARACTER_STORE);
  let data;
  try {
    data = account ? await GmApi.characters(account) : { items: [], emptyMessage: "请先选择账号。" };
  } catch (error) {
    listLoadFailed("角色列表", error);
    throw error;
  }
  characterRows = data.items;
  if (!characterRows.length) {
    select.innerHTML = '<option value="">尚未创建角色</option>';
    storeValue(CHARACTER_STORE, "");
  } else {
    select.innerHTML = characterRows.map(row => `<option value="${esc(row.id)}">${esc(row.name)} · Lv.${row.level}</option>`).join("");
    const wanted = characterRows.find(row => String(row.id) === String(previous)) || characterRows[0];
    select.value = String(wanted.id);
    storeValue(CHARACTER_STORE, String(wanted.id));
  }
  await loadDetail(data.emptyMessage);
}

function resetForms(value) {
  const currencies = Array.isArray(value.allCurrencies) ? value.allCurrencies : [];
  const preferred = currencies.find(row => row.key === "cera") || currencies[0];
  formState.characterId = value.id;
  formState.itemId = "";
  formState.itemName = "";
  formState.count = "1";
  formState.upgrade = "0";
  formState.refine = "0";
  formState.mode = "direct";
  formState.ampAttribute = "无增幅";
  formState.ampLevel = "0";
  formState.level = String(value.level ?? "");
  formState.exp = "";
  formState.gold = String(value.gold ?? "");
  formState.currencyKey = preferred ? preferred.key : "";
  formState.currencyOp = "set";
  formState.currencyAmount = "0";
  formState.notice = "";
}

function characterKey(value) {
  return value ? value.account + "/" + value.name : "";
}

async function loadDetail(emptyMessage) {
  const id = Number($("#characters").value);
  if (!id) {
    detail = null;
    inventoryView = { key: "", data: null, loading: false, error: "" };
    mailboxView = { key: "", data: null, loading: false, error: "" };
    // 0 角色账号要给"该切到谁"的指引，而不是干巴巴一句"尚未创建角色"。
    const account = $("#accounts").value;
    const others = accountRows
      .filter(row => String(row.id) !== String(account) && Number(row.characters) > 0)
      .map(row => `${row.id} 有 ${row.characters} 个角色`)
      .slice(0, 3)
      .join("、");
    $("#recipientDetails").textContent = others
      ? `账号 ${account || "（未选）"} 下没有角色，请在上方切换账号（${others}）`
      : (emptyMessage || "此账号尚未创建角色。");
    return;
  }
  detail = await GmApi.characterById(id);
  const value = detail.detail;
  storeValue(CHARACTER_STORE, String(id));
  if (formState.characterId !== value.id) resetForms(value);
  if (inventoryView.key !== characterKey(value)) {
    inventoryView = { key: "", data: null, loading: false, error: "" };
    mailboxView = { key: "", data: null, loading: false, error: "" };
    questView = { key: "", data: null, loading: false, error: "", q: "", category: "*", status: "*", job: "mine", page: 1, size: 50 };
    careerView = { key: "", data: null, loading: false, error: "" };
    careerForm = { job: null, branch: null, awakening: null };
    inventoryDirty = true;
    mailboxDirty = true;
    questDirty = true;
    careerDirty = true;
  }
  $("#recipientDetails").textContent = `当前角色 #${value.id} · ${value.account} / ${value.name} · Lv.${value.level} · 版本 ${value.revision} · 可执行 GM 写操作`;
  // 试衣间：登录后自动选中的第一个角色是「后到」的——用户先点开试衣间时 detail 还是 null，
  // 之前会一直停在「角色 #-」和「正在合成纸娃娃预览…」。角色信息一到位就补一次加载。
  if (page === "wardrobe" && wardrobeView.key !== characterKey(value)) {
    wardrobeDirty = true;
    await loadWardrobe(true);
  }
}

async function reloadCharacter() {
  const id = Number($("#characters").value);
  if (!id) return;
  detail = await GmApi.characterById(id);
  const value = detail.detail;
  formState.level = String(value.level);
  formState.gold = String(value.gold);
  const option = [...$("#characters").options].find(row => row.value === String(value.id));
  if (option) option.textContent = `${value.name} · Lv.${value.level}`;
  $("#recipientDetails").textContent = `当前角色 #${value.id} · ${value.account} / ${value.name} · Lv.${value.level} · 版本 ${value.revision} · 可执行 GM 写操作`;
  render();
}

function panel(title, body, refreshable = true) {
  const refresh = refreshable ? '<button type="button" class="panel-refresh" data-refresh-local title="更新当前数据" aria-label="更新数据">↻</button>' : "";
  return `<section class="panel"><div class="panel-head"><h3>${esc(title)}</h3>${refresh}</div><div class="panel-body">${body}</div></section>`;
}

function emptyPanel(message) {
  return panel("请选择角色", `<p>${esc(message || "请选择账号与角色后开始管理。")}</p><p class="notice">账号、角色、物品检索、操作记录、背包、邮箱、任务、职业/装备编辑与试衣间已经接通；选中角色后可执行发物品、等级/经验、金币/货币、全服公告、踢下线、任务与转职写操作。</p>`);
}

function mapPanel() {
  const rows = [...GmApi.ROUTES, GmApi.ICON_ROUTE];
  const readBody = `<div class="table-wrap"><table><thead><tr><th>#</th><th>100 版调用</th><th>本服目标</th><th>状态</th></tr></thead><tbody>`
    + rows.map((row, index) => `<tr><td>${index + 1}</td><td><code>${esc(row.method)} ${esc(row.source)}</code></td><td>${esc(row.target)}</td><td>${row.enabled ? "已接通" : '<span class="muted">灰显</span>'}</td></tr>`).join("")
    + `</tbody></table></div>`;
  const opsBody = `<div class="table-wrap"><table><thead><tr><th>操作</th><th>方法</th><th>本服接口</th><th>说明</th></tr></thead><tbody>`
    + GmApi.OPERATIONS.map(row => `<tr><td><code>${esc(row.id)}</code></td><td>${esc(row.method)}</td><td><code>${esc(row.target)}</code></td><td>${esc(row.note)}</td></tr>`).join("")
    + `</tbody></table></div>`;
  return `<section class="panel panel-wide"><div class="panel-head"><h3>接口映射</h3></div><div class="panel-body">${readBody}${opsBody}` +
    `<p class="notice">映射与响应归一写在 <code>/gm/gm-api-adapter.js</code>；写请求固定带 <code>X-GM-Request: 1</code>、同源 Origin 与 <code>confirm: true</code>，服务端逐项写审计。</p></div></section>`;
}

function walletPanel(value) {
  const wallet = value.wallet;
  if (!wallet) return panel("账号钱包", '<p class="notice">钱包读取失败或该角色尚未初始化钱包。</p>');
  const rows = [`<tr><td>金币</td><td>${number(wallet.gold)}</td><td>角色</td></tr>`];
  for (const item of value.currencies) rows.push(`<tr><td>${esc(item.label || item.key)}</td><td>${number(item.amount)}</td><td>${item.account ? "账号共享" : "角色"}</td></tr>`);
  if (wallet.vault) rows.push(`<tr><td>账号金库</td><td>${number(wallet.vault.gold)}</td><td>容量 ${number(wallet.vault.capacity)}</td></tr>`);
  return panel("账号钱包", `<div class="table-wrap"><table><thead><tr><th>项目</th><th>数量</th><th>归属</th></tr></thead><tbody>${rows.join("")}</tbody></table></div>`);
}

function statsPanel(value) {
  const stats = value.stats && value.stats.stats;
  if (!stats) return panel("基础属性", '<p class="notice">属性计算器未装配或读取失败。</p>');
  const labels = {
    maxHp: "最大 HP", maxMp: "最大 MP", physicalAttack: "物理攻击", physicalDefense: "物理防御",
    magicalAttack: "魔法攻击", magicalDefense: "魔法防御", fireResistance: "火抗", waterResistance: "水抗",
    darkResistance: "暗抗", lightResistance: "光抗", inventoryLimit: "背包负重", mpRecovery: "MP 恢复",
    moveSpeed: "移动速度", attackSpeed: "攻击速度", castSpeed: "施放速度", hitRecovery: "硬直恢复",
    jumpPower: "跳跃力", weight: "体重"
  };
  const rows = Object.entries(stats).map(([key, value]) => `<tr><td>${esc(labels[key] || key)}</td><td>${number(value)}</td></tr>`).join("");
  return panel("基础属性", `<div class="table-wrap"><table><thead><tr><th>项目</th><th>数值</th></tr></thead><tbody>${rows}</tbody></table></div><p class="notice">${esc(value.stats.note || "服务端按等级与转职计算的基础属性。")}</p>`);
}

function currencyOptions(value) {
  const rows = Array.isArray(value.allCurrencies) ? value.allCurrencies : [];
  if (!rows.length) return '<option value="">钱包未读到货币</option>';
  return rows.map(row => `<option value="${esc(row.key)}"${row.key === formState.currencyKey ? " selected" : ""}>`
    + `${esc(row.label || row.key)} · ${number(row.amount)}${row.account ? " · 账号共享" : ""}</option>`).join("");
}

function currentCurrency(value) {
  const rows = Array.isArray(value.allCurrencies) ? value.allCurrencies : [];
  return rows.find(row => row.key === formState.currencyKey) || null;
}

function grantPanel(value) {
  return panel("发放物品", `<form id="grantForm">
    <div class="form-grid">
      <label>物品 ID<input id="grantItemId" inputmode="numeric" autocomplete="off" value="${esc(formState.itemId)}" placeholder="例如 100"></label>
      <label>物品名称<input id="grantItemName" readonly value="${esc(formState.itemName)}" placeholder="输入 ID 后点「校验物品」"></label>
      <label>数量<input id="grantCount" type="number" min="1" max="99999" value="${esc(formState.count)}"></label>
      <label>发放方式<select id="grantMode">
        <option value="direct"${formState.mode === "direct" ? " selected" : ""}>直接入包（要求角色离线）</option>
        <option value="mail"${formState.mode === "mail" ? " selected" : ""}>邮件发送（在线也可）</option>
      </select></label>
      <label>强化等级（普通装备 0–31 / 勋章 0–20）<input id="grantUpgrade" type="number" min="0" max="31" value="${esc(formState.upgrade)}"></label>
      <label>锻造等级（0–99）<input id="grantRefine" type="number" min="0" max="99" value="${esc(formState.refine)}"></label>
      <label>增幅属性<select id="grantAmpAttribute">
        <option value="无增幅"${formState.ampAttribute === "无增幅" ? " selected" : ""}>无增幅</option>
        <option value="力量"${formState.ampAttribute === "力量" ? " selected" : ""}>力量</option>
        <option value="智力"${formState.ampAttribute === "智力" ? " selected" : ""}>智力</option>
        <option value="体力"${formState.ampAttribute === "体力" ? " selected" : ""}>体力</option>
        <option value="精神"${formState.ampAttribute === "精神" ? " selected" : ""}>精神</option>
      </select></label>
      <label>增幅等级（0–31）<input id="grantAmpLevel" type="number" min="0" max="31" value="${esc(formState.ampLevel)}"></label>
    </div>
    <p id="grantHint" class="notice" hidden></p>
    <div class="form-actions">
      <small>普通装备强化 0–31、增幅等级 0–31（选属性后 1–31）；工会勋章强化 0–20 且不能增幅。物品名称与图标来自物品检索/详情接口；直接入包由服务端拒绝在线角色，邮件发送不要求小退。</small>
      <div><button type="button" id="grantLookup" class="quiet">校验物品</button> <button class="primary" type="submit">发放物品</button></div>
    </div>
  </form>`);
}

function levelPanel(value) {
  return panel("等级与经验", `<form id="levelForm">
    <div class="form-grid">
      <label>当前等级<input readonly value="${esc(value.level)}"></label>
      <label>目标等级（服务端范围 1–95）<input id="levelValue" type="number" min="1" max="95" value="${esc(formState.level)}"></label>
    </div>
    <div class="form-actions"><small>level 命令保留已学技能；角色在线时服务端拒绝。</small><button class="primary" type="submit">修改等级</button></div>
  </form>
  <form id="expForm" class="form-divider">
    <div class="form-grid">
      <label>累计经验（服务端范围 0–6000000000）<input id="expValue" type="number" min="0" max="6000000000" value="${esc(formState.exp)}" placeholder="例如 3320457250"></label>
      <label>换算说明<span class="muted">按 exp-table 反推等级后执行 level</span></label>
    </div>
    <div class="form-actions"><small>设置的是累计经验，不是本级增量；越界由服务端返回既有错误文本。</small><button class="primary" type="submit">设置经验</button></div>
  </form>`);
}

function moneyPanel(value) {
  const row = currentCurrency(value);
  const scope = row ? `${row.account ? "账号共享" : "角色"} · 当前 ${number(row.amount)}` : "钱包未读到货币";
  return panel("金币与货币", `<form id="goldForm">
    <div class="form-grid">
      <label>当前金币<input readonly value="${number(value.gold)}"></label>
      <label>目标金币（服务端范围 0–2147483647）<input id="goldValue" type="number" min="0" max="2147483647" value="${esc(formState.gold)}"></label>
    </div>
    <div class="form-actions"><small>金币是角色钱包字段，不是账号金库；金库与黑钻暂未接入本页。</small><button class="primary" type="submit">保存金币</button></div>
  </form>
  <form id="currencyForm" class="form-divider">
    <div class="form-grid">
      <label>货币<select id="currencyKey">${currencyOptions(value)}</select></label>
      <label>操作<select id="currencyOp">
        <option value="set"${formState.currencyOp === "set" ? " selected" : ""}>设为 set</option>
        <option value="add"${formState.currencyOp === "add" ? " selected" : ""}>增加 add</option>
        <option value="sub"${formState.currencyOp === "sub" ? " selected" : ""}>减少 sub</option>
      </select></label>
      <label>数量（服务端范围 0–2147483647）<input id="currencyAmount" type="number" min="0" max="2147483647" value="${esc(formState.currencyAmount)}"></label>
      <label>归属<input id="currencyScope" readonly value="${esc(scope)}"></label>
    </div>
    <div class="form-actions"><small>账号共享货币走 /api/account-currency，其余走 /api/currency；set/add/sub 由服务端复核。</small><button class="primary" type="submit">修改货币</button></div>
  </form>`);
}

function noticePanel(value) {
  return panel("全服公告", `<form id="noticeForm">
    <label>公告正文（服务端上限 600 字节，UTF-8）
      <textarea id="noticeText" maxlength="200" placeholder="例如：今晚 22:00 例行维护，请提前下线。">${esc(formState.notice)}</textarea>
    </label>
    <div class="form-actions">
      <small>固定标题「系统公告」，广播给所有已进入世界的在线连接；不写库、不改喇叭扣减。当前 <span id="noticeBytes">0</span> 字节。</small>
      <button class="primary" type="submit">发布全服公告</button>
    </div>
  </form>`);
}

function kickPanel(value) {
  return panel("踢下线", `<form id="kickForm">
    <div class="form-grid">
      <label>当前目标<input readonly value="${esc(value.account)} / ${esc(value.name)} · Lv.${esc(value.level)}"></label>
      <label>在线状态<input readonly value="以服务端在线连接目录为准"></label>
    </div>
    <div class="form-actions">
      <small>角色踢回选角走 /api/kick；断开账号连接走 /api/disconnect（与重复登录顶号同一回调）。离线时服务端返回错误文本并写审计。</small>
      <div><button type="submit" class="danger-button" data-kick="character">角色踢回选角</button>
        <button type="submit" class="danger-button" data-kick="account">断开账号连接</button></div>
    </div>
  </form>`);
}

function renderOverview() {
  const content = $("#content");
  if (!detail) {
    content.innerHTML = emptyPanel($("#recipientDetails").textContent);
    return;
  }
  const value = detail.detail;
  const parsed = value.parsed || {};
  const role = value.job ?? "-";
  content.innerHTML = `
    <section class="character-summary">
      <div class="character-emblem">${esc(String(value.name || "?").slice(0, 1))}</div>
      <div class="character-summary-copy">
        <span class="section-kicker">ADVENTURER PROFILE / GM</span>
        <h2>${esc(value.name)} <small>Lv.${esc(value.level)}</small></h2>
        <p>${esc(value.account)} <span>·</span> 角色 #${value.id} <span>·</span> 职业 ${esc(role)} / 转职 ${esc(value.growType)} <span>·</span> 版本 ${esc(value.revision)}</p>
      </div>
      <span class="presence"><i></i>可写</span>
    </section>
    <div class="overview-metrics">
      <div class="overview-metric"><span>金币</span><strong>${number(value.gold)}</strong><small>角色钱包</small></div>
      <div class="overview-metric"><span>点券</span><strong>${number(value.cera)}</strong><small>账号共享</small></div>
      <div class="overview-metric"><span>SP / TP</span><strong>${number(parsed.sp)} / ${number(parsed.tp)}</strong><small>已学习技能 ${number(parsed.skills)}</small></div>
      <div class="overview-metric"><span>已完成任务</span><strong>${number(parsed.quests)}</strong><small>存档版本 ${esc(value.revision)}</small></div>
    </div>
    ${grantPanel(value)}
    ${levelPanel(value)}
    ${moneyPanel(value)}
    ${noticePanel(value)}
    ${kickPanel(value)}
    ${walletPanel(value)}
    ${statsPanel(value)}
    ${panel("角色摘要", `<p class="notice">${esc(value.summary || "没有读到 account show 摘要。")}</p><p class="muted">位置 ${esc(parsed.position || "-")} · 剧情进度 ${number(parsed.story)}</p>`)}
    ${panel("仍未接通", `<ul class="gm-off-list"><li>职业/觉醒编辑、装备槽与装备属性工作台</li><li>物品改造/词条编辑、删除物品、清空容器</li><li>任务与称号批处理、试衣间</li><li>活动开关、运行配置、团本时段</li></ul><p class="notice">本批只接通发物品、等级/经验、金币/货币、全服公告、踢下线与背包/邮箱只读视图；以上入口保持灰显。</p>`, false)}
    ${mapPanel()}`;
  bindOverviewForms(value);
}

function bindText(selector, key, event = "input") {
  const element = $(selector);
  if (!element) return null;
  element.value = formState[key];
  element.addEventListener(event, () => { formState[key] = element.value; });
  return element;
}

function setGrantHint(text, error = false) {
  const element = $("#grantHint");
  if (!element) return;
  element.hidden = !text;
  element.textContent = text || "";
  element.className = "notice" + (error ? " danger" : "");
}

async function lookupGrantItem() {
  const raw = String(formState.itemId || "").trim();
  const id = Number(raw);
  if (!raw || !Number.isSafeInteger(id) || id <= 0) {
    formState.itemName = "";
    if ($("#grantItemName")) $("#grantItemName").value = "";
    setGrantHint("请输入正整数物品 ID。", true);
    return null;
  }
  setGrantHint("正在校验物品 #" + id + "…");
  try {
    const item = await GmApi.item(id);
    formState.itemName = item.name || "";
    if ($("#grantItemName")) $("#grantItemName").value = formState.itemName;
    setGrantHint(`#${item.id} ${item.name || "未命名"} · ${item.kind || "未知类型"} · 最低等级 ${item.minLevel ?? "-"} · 叠加 ${item.stackLimit ?? "-"} · 强化上限 ${item.maxUpgrade ?? "-"}`);
    return item;
  } catch (error) {
    formState.itemName = "";
    if ($("#grantItemName")) $("#grantItemName").value = "";
    setGrantHint(error.message, true);
    return null;
  }
}

function updateCurrencyScope(value) {
  const row = currentCurrency(value);
  const element = $("#currencyScope");
  if (element) element.value = row ? `${row.account ? "账号共享" : "角色"} · 当前 ${number(row.amount)}` : "钱包未读到货币";
}

function updateNoticeCounter() {
  const input = $("#noticeText");
  const output = $("#noticeBytes");
  if (!output) return;
  const bytes = input ? new TextEncoder().encode(input.value).length : 0;
  output.textContent = String(bytes);
  output.classList.toggle("danger", bytes > 600);
}

function updateAmpInputs() {
  const select = $("#grantAmpAttribute");
  const level = $("#grantAmpLevel");
  if (!select || !level) return;
  const enabled = select.value !== "无增幅";
  level.disabled = !enabled;
  if (!enabled) {
    level.value = "0";
    formState.ampLevel = "0";
  }
}

function bindOverviewForms(value) {
  bindText("#grantItemId", "itemId");
  bindText("#grantCount", "count");
  bindText("#grantUpgrade", "upgrade");
  bindText("#grantRefine", "refine");
  bindText("#grantMode", "mode", "change");
  bindText("#grantAmpAttribute", "ampAttribute", "change");
  bindText("#grantAmpLevel", "ampLevel");
  bindText("#levelValue", "level");
  bindText("#expValue", "exp");
  bindText("#goldValue", "gold");
  bindText("#currencyKey", "currencyKey", "change");
  bindText("#currencyOp", "currencyOp", "change");
  bindText("#currencyAmount", "currencyAmount");
  const noticeText = bindText("#noticeText", "notice");
  if (noticeText) noticeText.addEventListener("input", updateNoticeCounter);

  const itemInput = $("#grantItemId");
  if (itemInput) itemInput.addEventListener("change", () => { formState.itemId = itemInput.value.trim(); void lookupGrantItem(); });
  if ($("#grantLookup")) $("#grantLookup").onclick = () => run(async () => {
    const item = await lookupGrantItem();
    if (item) toast("物品校验通过：" + (item.name || "#" + item.id));
  });
  if ($("#currencyKey")) $("#currencyKey").addEventListener("change", () => updateCurrencyScope(value));
  if ($("#grantAmpAttribute")) $("#grantAmpAttribute").addEventListener("change", updateAmpInputs);
  updateAmpInputs();

  const grantForm = $("#grantForm");
  if (grantForm) grantForm.onsubmit = event => { event.preventDefault(); run(() => submitGrant(value)); };
  const levelForm = $("#levelForm");
  if (levelForm) levelForm.onsubmit = event => { event.preventDefault(); run(() => submitLevel(value)); };
  const expForm = $("#expForm");
  if (expForm) expForm.onsubmit = event => { event.preventDefault(); run(() => submitExp(value)); };
  const goldForm = $("#goldForm");
  if (goldForm) goldForm.onsubmit = event => { event.preventDefault(); run(() => submitGold(value)); };
  const currencyForm = $("#currencyForm");
  if (currencyForm) currencyForm.onsubmit = event => { event.preventDefault(); run(() => submitCurrency(value)); };
  const noticeForm = $("#noticeForm");
  if (noticeForm) noticeForm.onsubmit = event => { event.preventDefault(); run(() => submitNotice()); };
  const kickForm = $("#kickForm");
  if (kickForm) kickForm.onsubmit = event => {
    event.preventDefault();
    const mode = event.submitter && event.submitter.dataset.kick === "account" ? "account" : "character";
    run(() => submitKick(value, mode));
  };

  updateCurrencyScope(value);
  updateNoticeCounter();
  if (formState.itemId && !formState.itemName) void lookupGrantItem();
}

async function submitGrant(value) {
  const itemInput = $("#grantItemId");
  if (itemInput) formState.itemId = itemInput.value.trim();
  const item = await lookupGrantItem();
  if (!item) {
    feedback(($("#grantHint") && $("#grantHint").textContent) || "物品校验未通过。", true);
    return;
  }
  const mode = $("#grantMode") && $("#grantMode").value === "mail" ? "mail" : "direct";
  const itemId = Number(formState.itemId);
  const count = Number($("#grantCount")?.value ?? formState.count);
  const upgrade = Number($("#grantUpgrade")?.value || 0);
  const refine = Number($("#grantRefine")?.value || 0);
  const ampAttribute = $("#grantAmpAttribute") ? $("#grantAmpAttribute").value : "无增幅";
  const ampLevel = Number($("#grantAmpLevel")?.value || 0);
  if (!Number.isInteger(upgrade) || upgrade < 0 || upgrade > 31) { feedback("强化等级须为 0–31 的整数。", true); return; }
  if (ampAttribute !== "无增幅" && (!Number.isInteger(ampLevel) || ampLevel < 1 || ampLevel > 31)) {
    feedback("增幅等级须为 1–31 的整数。", true);
    return;
  }
  if (ampAttribute === "无增幅" && ampLevel !== 0) { feedback("增幅属性为「无增幅」时增幅等级须为 0。", true); return; }
  formState.mode = mode;
  formState.count = String(count);
  formState.upgrade = String(upgrade);
  formState.refine = String(refine);
  formState.ampAttribute = ampAttribute;
  formState.ampLevel = String(ampLevel);
  const label = mode === "mail" ? "邮件发送" : "直接入包";
  const ampText = ampAttribute === "无增幅" ? "无增幅" : `${ampAttribute} Lv.${ampLevel}`;
  if (!confirmAction([
    `将给账号 ${value.account} / 角色 ${value.name} ${label}物品：`,
    `「${item.name}」(#${itemId}) × ${count}`,
    `强化 ${upgrade} · 锻造 ${refine} · ${ampText}`
  ])) return;
  const result = await GmApi.grantItem(mode, { account: value.account, name: value.name, itemId, count, upgrade, refine, ampAttribute, ampLevel });
  const mail = result && typeof result === "object" && result.mail ? `（邮件 #${result.mail}）` : "";
  reportSuccess(`已${label}「${item.name}」× ${count}${mail}`, result);
  if (mode === "mail") {
    mailboxDirty = true;
    if (page === "mailbox") await loadMailbox(true);
  } else {
    inventoryDirty = true;
    if (page === "inventory") await loadInventory(true);
  }
}

async function submitLevel(value) {
  const next = Number($("#levelValue")?.value ?? formState.level);
  if (!confirmAction([`将把账号 ${value.account} / 角色 ${value.name} 的等级从 Lv.${value.level} 改为 Lv.${next}。`, "服务端会保留已学技能。"])) return;
  const result = await GmApi.setLevel(value.account, value.name, next);
  reportSuccess(`已将 ${value.name} 的等级改为 Lv.${next}`, result);
  await reloadCharacter();
}

async function submitExp(value) {
  const exp = Number($("#expValue")?.value ?? formState.exp);
  formState.exp = String(exp);
  if (!confirmAction([`将把账号 ${value.account} / 角色 ${value.name} 的累计经验设为 ${number(exp)}。`, "服务端会按 exp-table 反推等级后执行 level。"])) return;
  const result = await GmApi.setExp(value.account, value.name, exp);
  reportSuccess(`已设置 ${value.name} 的累计经验为 ${number(exp)}`, result);
  await reloadCharacter();
}

async function submitGold(value) {
  const gold = Number($("#goldValue")?.value ?? formState.gold);
  if (!confirmAction([`将把账号 ${value.account} / 角色 ${value.name} 的金币从 ${number(value.gold)} 改为 ${number(gold)}。`])) return;
  const result = await GmApi.setGold(value.account, value.name, gold);
  reportSuccess(`已将 ${value.name} 的金币改为 ${number(gold)}`, result);
  await reloadCharacter();
}

async function submitCurrency(value) {
  const keySelect = $("#currencyKey");
  const opSelect = $("#currencyOp");
  const key = keySelect ? keySelect.value : formState.currencyKey;
  const op = opSelect ? opSelect.value : formState.currencyOp;
  const amount = Number($("#currencyAmount")?.value ?? formState.currencyAmount);
  formState.currencyKey = key;
  formState.currencyOp = op;
  formState.currencyAmount = String(amount);
  const row = (Array.isArray(value.allCurrencies) ? value.allCurrencies : []).find(item => item.key === key);
  if (!row) {
    feedback("钱包没有读到这个货币，请先刷新。", true);
    return;
  }
  const label = { set: "设为", add: "增加", sub: "减少" }[op] || op;
  const scope = row.account ? "账号共享" : "角色";
  if (!confirmAction([`将把账号 ${value.account} 的${row.label || row.key}（${scope}，当前 ${number(row.amount)}）${label} ${number(amount)}。`])) return;
  const result = row.account
    ? await GmApi.setAccountCurrency(value.account, row.key, op, amount)
    : await GmApi.setCurrency(value.account, value.name, row.key, op, amount);
  reportSuccess(`已修改${row.label || row.key}：${label} ${number(amount)}`, result);
  await reloadCharacter();
}

async function submitNotice() {
  const text = String(($("#noticeText")?.value ?? formState.notice) || "").trim();
  if (!text) {
    feedback("请先输入公告正文。", true);
    return;
  }
  if (!confirmAction([`将向全服在线玩家广播公告：`, text])) return;
  const result = await GmApi.notice(text);
  reportSuccess("全服公告已发送", result);
}

async function submitKick(value, mode) {
  if (mode === "account") {
    if (!confirmAction([`将断开账号 ${value.account} 的在线连接（与重复登录顶号同一断线回调）。`])) return;
    const result = await GmApi.disconnect(value.account);
    reportSuccess(`已请求断开账号 ${value.account}`, result);
    return;
  }
  if (!confirmAction([`将把角色 ${value.name}（账号 ${value.account}）踢回选角界面。`])) return;
  const result = await GmApi.kick(value.account, value.name);
  reportSuccess(`已请求让 ${value.name} 回到选角`, result);
}

function catalogProgress() {
  if (catalog.loading) return "搜索中…";
  if (!catalog.searched) return "输入物品 ID 或名称后搜索；留空可浏览全部物品。";
  const start = catalog.items.length ? catalog.offset + 1 : 0;
  return `找到 ${number(catalog.total)} 项 · 当前 ${start}–${number(catalog.offset + catalog.items.length)} 项`;
}

function itemCards() {
  if (catalog.loading) return '<p class="empty-cart">正在读取物品索引…</p>';
  if (!catalog.searched) return '<p class="empty-cart">还没有搜索。请输入关键词，例如「复活币」。</p>';
  if (!catalog.items.length) return '<p class="empty-cart">没有匹配的物品，请调整关键词。</p>';
  return catalog.items.map(item => `<article class="item-card rarity-${esc(item.rarity)}">
    <div class="item-top">
      <span class="icon-frame"><img src="${esc(GmApi.iconUrl(item.id))}" loading="lazy" width="36" height="36" alt=""><span class="icon-placeholder" hidden title="图标不可用">无图</span></span>
      <h3>${esc(item.name || "未命名物品")}</h3>
    </div>
    <p class="item-id">#${item.id}</p>
    <p>${item.kind === "equipment" ? "装备" : "道具"} · Lv.${esc(item.level)} <span class="rarity-label">${esc(rarityNames[item.rarity] || "特殊")}</span></p>
    <p class="muted">${esc(item.subcategoryName || item.categoryName || "未分类")}</p>
    <button type="button" class="quiet" data-grant="${item.id}" ${item.sendable === false ? "disabled" : ""} title="${item.sendable === false ? "目录伪条目，无法发放" : "带入发放表单"}">选为发放物品</button>
  </article>`).join("");
}

function renderCatalog() {
  const previous = catalog.next < 0;
  $("#content").innerHTML = `
    <div class="catalog-banner">
      <div><p class="eyebrow">RESOURCE LIBRARY</p><h2>物品资源库</h2><p>接 /api/items/search、/api/items/{id} 与 /api/items/{id}/icon；「选为发放物品」会把编号带入角色概览的发放表单。</p></div>
      <span class="library-count">${number(catalog.total)}<small>命中物品</small></span>
    </div>
    ${panel("物品检索", `<form id="catalogForm" class="search"><input id="query" maxlength="40" value="${esc(catalog.q)}" placeholder="输入物品 ID 或名称，例如：复活币"><button class="primary">搜索</button><button type="button" class="quiet" id="resetSearch">清空</button></form>
      <div class="search-progress"><span id="searchProgress">${esc(catalogProgress())}</span><button type="button" id="previous" class="quiet" ${catalog.offset <= 0 || catalog.loading ? "disabled" : ""}>上一页</button><button type="button" id="next" class="quiet" ${previous || catalog.loading ? "disabled" : ""}>下一页</button></div>
      <div id="items" class="item-grid">${itemCards()}</div>`)}`;
  const form = $("#catalogForm");
  if (form) form.onsubmit = event => { event.preventDefault(); run(() => searchItems(0)); };
  if ($("#resetSearch")) $("#resetSearch").onclick = () => { catalog.q = ""; run(() => searchItems(0)); };
  if ($("#previous")) $("#previous").onclick = () => run(() => searchItems(Math.max(catalog.offset - catalog.size, 0)));
  if ($("#next")) $("#next").onclick = () => run(() => searchItems(catalog.offset + catalog.size));
  document.querySelectorAll("#items .icon-frame img").forEach(image => image.addEventListener("error", () => {
    image.hidden = true;
    const placeholder = image.nextElementSibling;
    if (placeholder) placeholder.hidden = false;
  }, { once: true }));
  document.querySelectorAll("#items [data-grant]").forEach(button => button.addEventListener("click", () => {
    const id = Number(button.dataset.grant);
    const item = catalog.items.find(row => Number(row.id) === id);
    run(async () => {
      if (!detail) {
        feedback("请先在上方选择账号与角色。", true);
        return;
      }
      formState.itemId = String(id);
      formState.itemName = item ? item.name : "";
      await switchPage("overview");
      await lookupGrantItem();
      feedback(`已把物品 ${item ? "「" + item.name + "」" : "#" + id} 带入发放表单。`);
      if ($("#grantCount")) $("#grantCount").focus();
    });
  }));
}

async function searchItems(offset) {
  const query = $("#query") ? $("#query").value.trim() : catalog.q;
  catalog.q = query;
  catalog.loading = true;
  renderCatalog();
  try {
    const data = await GmApi.items(query, offset, catalog.size);
    catalog.items = data.items;
    catalog.total = data.total;
    catalog.offset = offset;
    catalog.next = data.next;
    catalog.searched = true;
  } finally {
    catalog.loading = false;
    renderCatalog();
  }
}

function timeText(seconds) {
  if (!seconds) return "永久";
  const date = new Date(Number(seconds) * 1000);
  return Number.isNaN(date.getTime()) ? "-" : date.toLocaleString("zh-CN", { hour12: false });
}

function createdText(seconds) {
  if (!seconds) return "-";
  const date = new Date(Number(seconds) * 1000);
  return Number.isNaN(date.getTime()) ? "-" : date.toLocaleString("zh-CN", { hour12: false });
}

function itemIconCell(item) {
  return `<span class="table-icon"><img src="${esc(GmApi.iconUrl(item.id))}" loading="lazy" alt=""><span class="icon-placeholder" hidden>无图</span></span>`;
}

function renderInventory() {
  if (!detail) {
    $("#content").innerHTML = emptyPanel("请选择账号与角色后查看背包。");
    return;
  }
  const data = inventoryView.data;
  const items = data ? data.items : [];
  const rows = items.map(item => `<tr>
    <td>${esc(item.listName || item.list)}<small>槽位 ${esc(item.slot)} · UID ${esc(item.uidText || item.uid)}</small></td>
    <td>${itemIconCell(item)}<strong>${esc(item.name || "未命名")}</strong><small>#${esc(item.id)} · ${esc(item.kind || "-")}</small></td>
    <td>${number(item.count)}</td>
    <td>+${esc(item.upgrade || 0)} / 锻造 ${esc(item.refine || 0)}</td>
    <td>${item.amplifyType ? `增幅 ${esc(item.amplifyType)}:${esc(item.amplifyValue)}` : "-"}</td>
    <td>${esc(timeText(item.expire))}</td>
    <td>${item.locked ? '<span class="pill">已锁定</span>' : '<span class="muted">可操作</span>'}${item.isSealed ? ' <span class="pill">已封装</span>' : ""}</td>
  </tr>`).join("");
  const body = inventoryView.loading
    ? '<p class="empty-cart">正在读取背包…</p>'
    : inventoryView.error
      ? `<p class="empty-cart danger">${esc(inventoryView.error)}</p>`
      : !data
        ? '<p class="empty-cart">还没有读取背包。</p>'
        : !items.length
          ? '<p class="empty-cart">背包里没有物品。</p>'
          : `<div class="table-wrap"><table class="inventory-table"><thead><tr><th>位置</th><th>物品</th><th>数量</th><th>强化 / 锻造</th><th>增幅</th><th>期限</th><th>状态</th></tr></thead><tbody>${rows}</tbody></table></div>`;
  $("#content").innerHTML = `
    <div class="catalog-banner">
      <div><p class="eyebrow">INVENTORY</p><h2>背包与装备</h2><p>只读视图：GET /api/characters/{account}/{name}/inventory；发放物品后自动刷新。</p></div>
      <span class="library-count">${number(items.length)}<small>件物品</small></span>
    </div>
    ${panel("背包物品", `${data ? `<p class="notice">金币 ${number(data.gold)} · 复活币 ${number(data.reviveCoins)} · 胜利点数 ${number(data.winPoints)} · 背包扩展 ${number(data.expansion)} · 仓库容量 ${number(data.cargoCapacity)}</p>` : ""}${body}`)}`;
  document.querySelectorAll("#content .table-icon img").forEach(image => image.addEventListener("error", () => {
    image.hidden = true;
    const placeholder = image.nextElementSibling;
    if (placeholder) placeholder.hidden = false;
  }, { once: true }));
}

function renderMailbox() {
  if (!detail) {
    $("#content").innerHTML = emptyPanel("请选择账号与角色后查看邮箱。");
    return;
  }
  const data = mailboxView.data;
  const mails = data ? data.mails : [];
  const rows = mails.map(mail => {
    const attachments = Array.isArray(mail.attachments) && mail.attachments.length
      ? mail.attachments.map(row => `<span>${esc(row.name || "物品 #" + row.itemId)} ×${number(row.count)}</span>`).join("")
      : '<span class="muted">无附件</span>';
    const states = [mail.expired ? '<span class="pill danger">已过期</span>' : "", mail.system ? '<span class="pill">系统</span>' : "", mail.deletable ? "" : '<span class="pill">不可删除</span>'].filter(Boolean).join(" ");
    return `<tr>
      <td>${esc(mail.sender || "-")}<small>#${esc(mail.id)} · 状态 ${esc(mail.state)}</small></td>
      <td class="mail-subject"><strong>${esc(mail.text || "（无正文）")}</strong><small>${esc(createdText(mail.created))}</small></td>
      <td><div class="mail-attachments">${attachments}</div></td>
      <td>${number(mail.gold)}</td>
      <td>${esc(createdText(mail.created))}<small>到期 ${esc(timeText(mail.expires))}</small></td>
      <td>${states || '<span class="muted">-</span>'}</td>
    </tr>`;
  }).join("");
  const body = mailboxView.loading
    ? '<p class="empty-cart">正在读取邮箱…</p>'
    : mailboxView.error
      ? `<p class="empty-cart danger">${esc(mailboxView.error)}</p>`
      : !data
        ? '<p class="empty-cart">还没有读取邮箱。</p>'
        : !mails.length
          ? '<p class="empty-cart">邮箱是空的。</p>'
          : `<div class="table-wrap"><table class="mail-table"><thead><tr><th>发件人</th><th>内容</th><th>附件</th><th>金币</th><th>时间</th><th>状态</th></tr></thead><tbody>${rows}</tbody></table></div>`;
  $("#content").innerHTML = `
    <div class="catalog-banner">
      <div><p class="eyebrow">MAILBOX</p><h2>角色邮箱</h2><p>只读视图：GET /api/characters/{account}/{name}/mails；邮件发放后自动刷新。</p></div>
      <span class="library-count">${number(mails.length)}<small>封邮件</small></span>
    </div>
    ${panel("邮件列表", `${data && data.notLoaded ? `<p class="notice">服务端还有 ${number(data.notLoaded)} 封未加载的邮件。</p>` : ""}${body}`)}`;
}

async function loadInventory(force = false) {
  const value = detail && detail.detail;
  if (!value) { render(); return; }
  const key = characterKey(value);
  if (!force && inventoryView.key === key && inventoryView.data && !inventoryDirty) { render(); return; }
  inventoryView = { key, data: inventoryView.key === key ? inventoryView.data : null, loading: true, error: "" };
  render();
  try {
    const data = await GmApi.inventory(value.account, value.name);
    inventoryView = { key, data, loading: false, error: "" };
    inventoryDirty = false;
  } catch (error) {
    inventoryView = { key, data: null, loading: false, error: error.message };
  }
  render();
}

async function loadMailbox(force = false) {
  const value = detail && detail.detail;
  if (!value) { render(); return; }
  const key = characterKey(value);
  if (!force && mailboxView.key === key && mailboxView.data && !mailboxDirty) { render(); return; }
  mailboxView = { key, data: mailboxView.key === key ? mailboxView.data : null, loading: true, error: "" };
  render();
  try {
    const data = await GmApi.mails(value.account, value.name);
    mailboxView = { key, data, loading: false, error: "" };
    mailboxDirty = false;
  } catch (error) {
    mailboxView = { key, data: null, loading: false, error: error.message };
  }
  render();
}

/* ───────────────────────── 注册策略 ───────────────────────── */
// 服务端只能看到 TCP 对端 IP；deviceId 是客户端自报的软指纹（登录器算 sha256(MACHINE-GUID|MAC|ProcessorId|卷序列号) 前 32 hex）。
// 因此默认桶是 ip+device（与改造前的计数键逐字节一致），页面上的说明也按这个口径写。
const REGISTER_BUCKETS = [["ip+device", "IP + 设备（默认，与改造前一致）"], ["ip", "仅 IP"], ["device", "仅设备指纹"]];
const REGISTER_APPLY = [["both", "两个入口都管"], ["token", "仅注册令牌口"], ["compat", "仅兼容注册口"]];
const REGISTER_VERDICT_TEXT = {
  register_disabled: "本服已关闭注册",
  ip_blocked: "来源 IP 在黑名单",
  device_required: "要求客户端上报设备标识",
  rate_limited: "窗口内账号数超限"
};

let registerView = { loading: false, data: null, buckets: null, error: "", draft: null };

function registerDraft(data) {
  const policy = (data && data.policy) || {};
  return {
    enabled: Boolean(policy.enabled),
    windowHours: Number(policy.windowHours) || 24,
    maxAccounts: Number(policy.maxAccounts) || 0,
    bucket: policy.bucket || "ip+device",
    requireDevice: Boolean(policy.requireDevice),
    applyTo: policy.applyTo || "both",
    whitelist: Array.isArray(policy.whitelist) ? policy.whitelist.join("\n") : "",
    blacklist: Array.isArray(policy.blacklist) ? policy.blacklist.join("\n") : ""
  };
}

async function loadRegisterPolicy(force = false) {
  if (!force && registerView.data) { render(); return; }
  registerView = { ...registerView, loading: true, error: "" };
  render();
  try {
    const [data, buckets] = await Promise.all([GmApi.registerPolicy(), GmApi.registerBuckets(50)]);
    registerView = { loading: false, data, buckets, error: "", draft: registerDraft(data) };
  } catch (error) {
    registerView = { ...registerView, loading: false, error: error.message };
  }
  render();
}

function registerPolicyForm() {
  const draft = registerView.draft || registerDraft(registerView.data);
  const data = registerView.data || {};
  const effective = data.effective || {};
  const stats = data.stats || {};
  const flags = data.flags || {};
  const select = (id, rows, value) => `<select id="${id}">${rows.map(([key, label]) =>
    `<option value="${esc(key)}"${key === value ? " selected" : ""}>${esc(label)}</option>`).join("")}</select>`;
  const statLine = `来源 ${data.source || "-"}　启动参数 --register-limit ${flags.registerLimit ?? "-"} / --register-window-hours ${flags.registerWindowHours ?? "-"}　今日放行 ${stats.allowedToday || 0} · 拒绝 ${stats.deniedToday || 0} · 活跃桶 ${stats.activeBuckets || 0}`;
  const updated = data.updatedAt ? `最近保存：${esc(data.updatedAt)}（${esc(data.updatedBy || "-")}）` : "尚未从 GM 保存过（当前用启动参数）";
  return panel("注册策略（保存即生效，不用重启）", `
    <div class="register-grid">
      <label class="field inline"><input type="checkbox" id="register-enabled"${draft.enabled ? " checked" : ""}> 启用注册限额</label>
      <label class="field">窗口小时<input type="number" id="register-window" min="1" max="8760" value="${esc(draft.windowHours)}"></label>
      <label class="field">窗口内最多账号数<input type="number" id="register-max" min="0" max="1000" value="${esc(draft.maxAccounts)}"></label>
      <label class="field">计数桶${select("register-bucket", REGISTER_BUCKETS, draft.bucket)}</label>
      <label class="field">生效入口${select("register-apply", REGISTER_APPLY, draft.applyTo)}</label>
      <label class="field inline"><input type="checkbox" id="register-require"${draft.requireDevice ? " checked" : ""}> 要求设备标识（软指纹，可伪造）</label>
    </div>
    <div class="register-lists">
      <label class="field">白名单（IP 或 CIDR，一行一条；命中直接放行，不计入限额）<textarea id="register-white" rows="4" spellcheck="false">${esc(draft.whitelist)}</textarea></label>
      <label class="field">黑名单（IP 或 CIDR，一行一条；优先于白名单，命中直接 403）<textarea id="register-black" rows="4" spellcheck="false">${esc(draft.blacklist)}</textarea></label>
    </div>
    <p class="notice">当前生效：${draft.enabled ? "已启用" : "已关闭"} · 每 <strong>${esc(effective.windowHours ?? draft.windowHours)}</strong> 小时最多 <strong>${esc(effective.maxAccounts ?? draft.maxAccounts)}</strong> 个账号 · 桶 <code>${esc(effective.bucket || draft.bucket)}</code> · 入口 <code>${esc(effective.applyTo || draft.applyTo)}</code>。${esc(updated)}</p>
    <p class="notice">${esc(data.note || "服务端只能看到 TCP 对端 IP；MAC / CPU 序列号 / 主板序列号读不到，deviceId 由客户端上报、可伪造，仅作辅助维度。")}</p>
    <div class="register-actions">
      <button type="button" id="registerSave">保存策略</button>
      <button type="button" class="quiet" data-register-act="reload">重新读取</button>
      <span class="muted">保存会写 <code>register-policy.json</code> 并追加 <code>register-policy-audit.jsonl</code>。</span>
    </div>
    <p class="notice">${esc(statLine)}</p>`);
}

function registerBucketTable() {
  const rows = (registerView.buckets && registerView.buckets.rows) || [];
  const body = rows.length
    ? rows.map(row => `<tr class="register-bucket-row">
        <td><code>${esc(row.port)}</code></td>
        <td><code>${esc(row.key)}</code></td>
        <td>${esc(row.ip || "-")}</td>
        <td>${esc(row.deviceHead || "-")}</td>
        <td>${number(row.used)} / ${row.max ? number(row.max) : "不限"}</td>
        <td>${esc(row.resetLocal || row.resetAt)}</td>
        <td>${row.ip ? `<button type="button" class="quiet" data-register-reset-ip="${esc(row.ip)}">解封该 IP</button>` : '<span class="muted">-</span>'}</td>
      </tr>`).join("")
    : '<tr><td colspan="7" class="muted">当前没有活跃计数桶。</td></tr>';
  return panel("计数桶（token / compat 两个入口）", `
    <div class="table-wrap"><table><thead><tr><th>入口</th><th>桶键</th><th>IP</th><th>设备前 8 位</th><th>已用 / 上限</th><th>重置时间</th><th>解封</th></tr></thead><tbody>${body}</tbody></table></div>
    <div class="register-actions">
      <button type="button" class="quiet" data-register-act="reload">刷新</button>
      <button type="button" class="quiet danger-button" data-register-act="reset-all">清空全部计数桶</button>
      <span class="muted">解封只清计数，不改策略；清空后同一 IP 立刻可以重新注册。</span>
    </div>`);
}

function renderRegisterPolicy() {
  if (registerView.loading && !registerView.data) {
    $("#content").innerHTML = panel("注册策略", '<p class="empty-cart">正在读取注册策略…</p>');
    return;
  }
  if (registerView.error) {
    $("#content").innerHTML = panel("注册策略", `<p class="notice error-notice">读取注册策略失败：${esc(registerView.error)}</p>
      <div class="register-actions"><button type="button" data-register-act="reload">重试</button></div>`);
    return;
  }
  $("#content").innerHTML = registerPolicyForm() + registerBucketTable();
}

async function submitRegisterPolicy() {
  const values = {
    enabled: $("#register-enabled").checked,
    windowHours: Number($("#register-window").value),
    maxAccounts: Number($("#register-max").value),
    bucket: $("#register-bucket").value,
    requireDevice: $("#register-require").checked,
    applyTo: $("#register-apply").value,
    whitelist: $("#register-white").value,
    blacklist: $("#register-black").value
  };
  registerView = { ...registerView, draft: values, error: "" };
  const saved = await GmApi.saveRegisterPolicy(values);
  const policy = (saved && saved.policy) || values;
  feedback(`注册策略已保存：${policy.enabled ? "启用" : "关闭"} · ${policy.windowHours}h / ${policy.maxAccounts} 个 · 桶 ${policy.bucket} · 入口 ${policy.applyTo}`);
  await loadRegisterPolicy(true);
}

async function resetRegisterBuckets(values) {
  const result = await GmApi.resetRegisterPolicy(values);
  feedback(result && result.message ? result.message : "已清空计数桶");
  await loadRegisterPolicy(true);
}

function renderAudit() {
  if (!audit) {
    $("#content").innerHTML = panel("操作记录", '<p class="empty-cart">还没有读取操作记录。</p>');
    return;
  }
  if (!audit.items.length) {
    $("#content").innerHTML = panel("操作记录", '<p class="empty-cart">服务端还没有审计记录。任何写操作都会追加到这里。</p>');
    return;
  }
  const rows = audit.items.map(row => `<tr><td>${esc(row.at)}</td><td>${esc(row.operator)}</td><td>${esc(row.characterId)}</td><td>${esc(row.action)}</td><td><code>${esc(row.command)}</code></td><td>${esc(row.result)}</td><td>${row.ok ? "成功" : "失败"}</td></tr>`).join("");
  $("#content").innerHTML = panel("操作记录（最近 100 条）", `<div class="table-wrap"><table><thead><tr><th>时间</th><th>操作人</th><th>账号 / 角色</th><th>动作</th><th>命令</th><th>结果</th><th>状态</th></tr></thead><tbody>${rows}</tbody></table></div><p class="notice">来自 /api/audit 的行数组；字段已由适配层归一为 at / characterId / action / command / result。</p>`);
}

/* ───────────────────────── 任务管理 ───────────────────────── */
const questStatusText = { todo: "可接", active: "进行中", done: "已完成" };

function questCategoryLabel(key) {
  const rows = questView.data && Array.isArray(questView.data.categories) ? questView.data.categories : [];
  const row = rows.find(category => category.key === key);
  return row ? row.label : (key === "*" ? "全部" : key);
}

function questProgressText(row) {
  if (row.status === "done") return "已完成";
  if (row.status === "active") return row.progress ? `条件 ${number(row.progress.state)} · 槽 ${number(row.progress.slot)}` : "进行中";
  return "未接取";
}

function questPreCell(row) {
  const rows = Array.isArray(row.pre) ? row.pre : [];
  if (!rows.length) return '<span class="muted">-</span>';
  return rows.map(pre => `<span class="quest-pre${pre.done ? " done" : ""}">${pre.done ? "" : "前置："}${esc(pre.name || "#" + pre.id)}</span>`).join("");
}

function questRow(row) {
  const actions = [
    row.status === "done" ? "" : `<button type="button" class="quiet" data-quest="${row.id}" data-op="complete" title="写完成标记并清进行中槽">完成</button>`,
    `<button type="button" class="quiet" data-quest="${row.id}" data-op="chain" title="补齐该任务整条前置链">整链</button>`,
    row.status === "todo" ? "" : `<button type="button" class="quiet danger-button" data-quest="${row.id}" data-op="reset" title="删除完成标记与进行中槽">删记录</button>`
  ].filter(Boolean).join("");
  return `<tr>
    <td><span class="quest-state quest-state-${esc(row.status)}">${esc(questStatusText[row.status] || row.status)}</span></td>
    <td class="mail-subject"><strong>${esc(row.name || "#" + row.id)}</strong><small>#${esc(row.id)} · ${esc(row.grade || "-")}</small></td>
    <td>${esc(questCategoryLabel(row.category))}</td>
    <td>Lv.${esc(row.minLevel)}</td>
    <td>${esc(questProgressText(row))}</td>
    <td class="quest-pre-cell">${questPreCell(row)}</td>
    <td class="quest-actions">${actions || '<span class="muted">-</span>'}</td>
  </tr>`;
}

function renderQuests() {
  if (!detail) { $("#content").innerHTML = emptyPanel("请选择账号与角色后查看任务。"); return; }
  const view = questView;
  const data = view.data;
  const rows = data && Array.isArray(data.quests) ? data.quests : [];
  const categories = data && Array.isArray(data.categories) ? data.categories : [];
  const counts = data && data.statusCounts ? data.statusCounts : { todo: 0, active: 0, done: 0 };
  const total = categories.reduce((sum, row) => sum + Number(row.count || 0), 0);
  const categoryChips = [{ key: "*", label: "全部", count: total }].concat(categories.map(row => ({ key: row.key, label: row.label, count: row.count })));
  const statusChips = [{ key: "*", label: "全部状态" }, { key: "todo", label: "可接", count: counts.todo },
    { key: "active", label: "进行中", count: counts.active }, { key: "done", label: "已完成", count: counts.done }];
  const chip = (row, key) => `<button type="button" class="quest-chip${row.key === view[key] ? " active" : ""}" data-quest-${key}="${esc(row.key)}">${esc(row.label)}${row.count == null ? "" : ` <b>${number(row.count)}</b>`}</button>`;
  const progress = view.loading ? "正在读取任务目录…" : !data ? "还没有读取任务。"
    : `第 ${data.page} / ${data.pages} 页 · 本页 ${rows.length} 条 · 匹配 ${number(data.matched)} · 可写完成 ${number(data.ids ? data.ids.length : 0)} 个`;
  const body = view.loading
    ? '<p class="empty-cart">正在读取任务目录…</p>'
    : view.error ? `<p class="empty-cart danger">${esc(view.error)}</p>`
      : !data ? '<p class="empty-cart">还没有读取任务。</p>'
        : !rows.length ? '<p class="empty-cart">当前筛选没有任务。</p>'
          : `<div class="table-wrap"><table class="quest-table"><thead><tr><th>状态</th><th>任务</th><th>类别</th><th>等级</th><th>进度</th><th>前置</th><th>操作</th></tr></thead><tbody>${rows.map(questRow).join("")}</tbody></table></div>
            <div class="search-progress"><span>${esc(progress)}</span>
              <button type="button" class="quiet" id="questPrev" ${data.page <= 1 || view.loading ? "disabled" : ""}>上一页</button>
              <button type="button" class="quiet" id="questNext" ${data.page >= data.pages || view.loading ? "disabled" : ""}>下一页</button></div>`;
  $("#content").innerHTML = `
    <div class="catalog-banner">
      <div><p class="eyebrow">QUEST CONTROL</p><h2>任务管理</h2><p>列表走 GET /api/characters/{account}/{name}/quest-search；单条完成/重置写 /api/quests/action，批量写 /api/quests/batch，全部经服务端目录与状态复核并写审计。</p></div>
      <span class="library-count">${number(data ? data.total : 0)}<small>当前筛选任务</small></span>
    </div>
    ${panel("任务筛选与批量", `<div class="quest-chip-row"><span>类型</span>${categoryChips.map(row => chip(row, "category")).join("")}</div>
      <div class="quest-chip-row"><span>状态</span>${statusChips.map(row => chip(row, "status")).join("")}</div>
      <form id="questFilter" class="catalog-search-row">
        <input id="questQuery" maxlength="40" value="${esc(view.q)}" placeholder="按任务名搜索">
        <input id="questId" inputmode="numeric" maxlength="5" placeholder="任务 ID">
        <button type="button" id="questById" class="quiet">补任务</button>
        <button type="button" id="questClear" class="quiet danger-button">清空任务记录</button>
        <button type="button" id="questAll" class="quiet">完成当前筛选</button>
        <button type="submit" class="primary">搜索</button>
      </form>
      <p class="notice">完成 = 写完成标记并清进行中槽；删记录 = 删除完成标记与进行中槽，任务回到可接。每日/重复与成就/称号任务不接受完成标记，服务端逐条拒绝。职业范围：${esc(view.job === "any" ? "全部职业任务" : "仅本职业")} · <button type="button" class="text-button" id="questJobScope">切换</button></p>`)}
    ${panel("任务列表", body)}`;
  bindQuests();
}

function bindQuests() {
  if ($("#questJobScope")) $("#questJobScope").onclick = () => run(async () => {
    questView.job = questView.job === "any" ? "mine" : "any";
    questView.page = 1;
    await loadQuests(true);
  });
  document.querySelectorAll("#content [data-quest-category]").forEach(button => button.onclick = () => run(async () => {
    questView.category = button.dataset.questCategory;
    questView.page = 1;
    await loadQuests(true);
  }));
  document.querySelectorAll("#content [data-quest-status]").forEach(button => button.onclick = () => run(async () => {
    questView.status = button.dataset.questStatus;
    questView.page = 1;
    await loadQuests(true);
  }));
  const form = $("#questFilter");
  if (form) form.onsubmit = event => {
    event.preventDefault();
    run(async () => {
      questView.q = $("#questQuery") ? $("#questQuery").value.trim() : "";
      questView.page = 1;
      await loadQuests(true);
    });
  };
  if ($("#questById")) $("#questById").onclick = () => run(async () => {
    const raw = String($("#questId") ? $("#questId").value : "").trim();
    if (!/^[0-9]{1,5}$/.test(raw) || Number(raw) < 1 || Number(raw) > 29999) { feedback("任务 ID 须为 1–29999 的整数。", true); return; }
    await submitQuestAction(Number(raw), "complete");
  });
  if ($("#questClear")) $("#questClear").onclick = () => run(submitQuestClear);
  if ($("#questAll")) $("#questAll").onclick = () => run(submitQuestBatch);
  if ($("#questPrev")) $("#questPrev").onclick = () => run(async () => { questView.page = Math.max(1, questView.page - 1); await loadQuests(true); });
  if ($("#questNext")) $("#questNext").onclick = () => run(async () => { questView.page += 1; await loadQuests(true); });
  document.querySelectorAll("#content [data-quest][data-op]").forEach(button => button.onclick = () => run(() =>
    submitQuestAction(Number(button.dataset.quest), button.dataset.op)));
}

async function loadQuests(force = false) {
  const value = detail && detail.detail;
  if (!value) { render(); return; }
  const key = characterKey(value);
  if (!force && questView.key === key && questView.data && !questDirty) { render(); return; }
  questView = { ...questView, key, loading: true, error: "" };
  render();
  try {
    const data = await GmApi.questSearch(value.account, value.name, {
      q: questView.q, category: questView.category, status: questView.status, job: questView.job,
      page: questView.page, pageSize: questView.size
    });
    questView = { ...questView, data, loading: false, error: "" };
    questDirty = false;
  } catch (error) {
    questView = { ...questView, data: null, loading: false, error: error.message };
  }
  render();
}

async function submitQuestAction(quest, op) {
  const value = detail && detail.detail;
  if (!value) { feedback("请先选择账号与角色。", true); return; }
  const row = (questView.data && Array.isArray(questView.data.quests) ? questView.data.quests : []).find(item => Number(item.id) === quest);
  const label = row ? `「${row.name}」(#${quest})` : `#${quest}`;
  if (op === "complete") {
    if (row && row.status === "done") { feedback(`任务 ${label} 已经是完成状态。`, true); return; }
    if (!confirmAction([`将给 ${value.account} / ${value.name} 写任务完成标记：${label}。`, "服务端会先复核任务目录与当前状态；每日/重复任务会被拒绝。"])) return;
    const result = await GmApi.questAction(value.account, value.name, quest, "complete");
    reportSuccess(`已完成任务 ${label}`, result);
  } else if (op === "reset") {
    if (row && row.status === "todo") { feedback(`任务 ${label} 没有可删除的记录。`, true); return; }
    if (!confirmAction([`将删除 ${value.account} / ${value.name} 的任务记录：${label}。`, "完成标记与进行中槽一起删除，任务回到可接；已发奖励不回收。"])) return;
    const result = await GmApi.questAction(value.account, value.name, quest, "reset");
    reportSuccess(`已重置任务 ${label}`, result);
  } else if (op === "chain") {
    if (!confirmAction([`将补全 ${value.name} 的任务整链：${label} 及其全部前置。`, "整链由服务端展开前置闭包后一次提交。"])) return;
    const result = await GmApi.questChain(value.account, value.name, quest);
    reportSuccess(`已补全任务整链 ${label}`, result);
  } else return;
  questDirty = true;
  await loadQuests(true);
  await reloadCharacter();
}

async function submitQuestBatch() {
  const value = detail && detail.detail;
  const data = questView.data;
  if (!value || !data) { feedback("请先读取任务列表。", true); return; }
  const ids = Array.isArray(data.ids) ? data.ids : [];
  if (!ids.length) { feedback("当前筛选没有可写完成的任务（每日/重复/成就/称号不参与批量）。", true); return; }
  if (!confirmAction([`将把当前筛选的 ${ids.length} 个任务一次写成完成：`, "不含每日、重复、成就与称号任务；服务端复核目录后原子提交。"])) return;
  const result = await GmApi.questBatch(value.account, value.name, ids);
  reportSuccess(`已提交 ${ids.length} 个任务的完成标记`, result);
  questDirty = true;
  await loadQuests(true);
  await reloadCharacter();
}

async function submitQuestClear() {
  const value = detail && detail.detail;
  if (!value) return;
  if (!confirmAction([`将清空 ${value.account} / ${value.name} 的全部任务完成记录。`, "只删完成标记，不动进行中槽；已发奖励不回收，操作写审计。"])) return;
  const result = await GmApi.questClear(value.account, value.name);
  reportSuccess("已清空任务完成记录", result);
  questDirty = true;
  await loadQuests(true);
  await reloadCharacter();
}

/* ───────────────────────── 职业与技能 ───────────────────────── */
function careerJobs() {
  const data = careerView.data;
  return data && Array.isArray(data.options) ? data.options : [];
}

function careerJobRow(job) {
  return careerJobs().find(row => Number(row.job) === Number(job));
}

function careerBranchRow(job, branch) {
  const row = careerJobRow(job);
  const branches = row && Array.isArray(row.branches) ? row.branches : [];
  return branches.find(item => Number(item.branch) === Number(branch));
}

function careerAwakenings(job, branch) {
  const row = careerBranchRow(job, branch);
  return row && Array.isArray(row.awakenings) ? row.awakenings : [];
}

function careerJobOptions(job) {
  return careerJobs().map(row => `<option value="${row.job}"${Number(row.job) === Number(job) ? " selected" : ""}>${esc(row.name || "职业 " + row.job)}</option>`).join("");
}

function careerBranchOptions(job, branch) {
  const row = careerJobRow(job);
  const branches = row && Array.isArray(row.branches) ? row.branches : [];
  return branches.map(item => `<option value="${item.branch}"${Number(item.branch) === Number(branch) ? " selected" : ""}>${esc(item.name || "分支 " + item.branch)}</option>`).join("");
}

function careerAwakeningOptions(job, branch, awakening) {
  return careerAwakenings(job, branch).map(stage => `<option value="${stage.stage}"${Number(stage.stage) === Number(awakening) ? " selected" : ""}>${esc(stage.name || (stage.stage === 0 ? "未觉醒" : stage.stage + " 觉"))}</option>`).join("");
}

function careerSelection() {
  const data = careerView.data;
  if (!data) return { job: 0, branch: 0, awakening: 0 };
  const job = careerForm.job == null ? data.job : careerForm.job;
  const branch = careerForm.branch == null ? data.branch : careerForm.branch;
  const awakening = careerForm.awakening == null ? data.awakening : careerForm.awakening;
  return { job: Number(job), branch: Number(branch), awakening: Number(awakening) };
}

function renderCareer() {
  const content = $("#content");
  if (!detail) { content.innerHTML = emptyPanel("请选择账号与角色后查看职业。"); return; }
  const view = careerView;
  const data = view.data;
  if (view.error) { content.innerHTML = panel("职业与技能", `<p class="empty-cart danger">${esc(view.error)}</p>`); return; }
  if (!data) { content.innerHTML = panel("职业与技能", `<p class="empty-cart">${view.loading ? "正在读取职业与技能…" : "还没有读取职业数据。"}</p>`); return; }
  const selection = careerSelection();
  const skills = Array.isArray(data.skills) ? data.skills : [];
  const skillRows = skills.map(skill => `<tr><td><code>${esc(skill.id)}</code></td><td>${esc(skill.name || "技能 " + skill.id)}</td><td>Lv.${esc(skill.level)}</td></tr>`).join("");
  const sp = data.sp == null ? "未初始化" : number(data.sp);
  const tp = data.tp == null ? "未初始化" : number(data.tp);
  content.innerHTML = `
    <div class="catalog-banner">
      <div><p class="eyebrow">CLASS &amp; SKILLS</p><h2>职业与技能</h2>
        <p>当前：Lv.${esc(data.level)} · ${esc(data.jobName)} · ${esc(data.branchName)} · ${esc(data.awakeningName)}　分支 ${esc(data.branch)} · 觉醒 ${esc(data.awakening)} · 版本 ${esc(data.rev)}</p></div>
      <div class="career-banner-side">
        <span class="quest-state ${data.online ? "quest-state-active" : "quest-state-todo"}">${data.online ? "在线" : "离线"}</span>
        <span class="library-count">${number(skills.length)}<small>已学技能</small></span>
      </div>
    </div>
    <div class="overview-metrics">
      <div class="overview-metric"><span>SP</span><strong>${esc(sp)}</strong><small>当前技能树可用</small></div>
      <div class="overview-metric"><span>TP</span><strong>${esc(tp)}</strong><small>当前技能树可用</small></div>
      <div class="overview-metric"><span>额外 SP</span><strong>${number(data.bonusSp)}</strong><small>非等级基础点数</small></div>
      <div class="overview-metric"><span>额外 TP</span><strong>${number(data.bonusTp)}</strong><small>非等级基础点数</small></div>
    </div>
    ${panel("转职与觉醒", `<form id="careerForm">
      <div class="form-grid">
        <label>基础职业<select id="careerJob">${careerJobOptions(selection.job)}</select></label>
        <label>转职分支<select id="careerBranch">${careerBranchOptions(selection.job, selection.branch)}</select></label>
        <label>觉醒阶段<select id="careerAwakening">${careerAwakeningOptions(selection.job, selection.branch, selection.awakening)}</select></label>
      </div>
      <div class="form-actions"><small>换基础职业要求账号离线（先点「踢回选角」）；同职业改分支/觉醒可在线提交。写入成功后角色会被送回选角，重新进入才按新职业投影技能、属性与外观。</small>
        <div><button type="button" class="quiet" id="careerKick" ${data.online ? "" : "disabled"}>踢回选角</button><button class="primary" type="submit">写入转职/觉醒</button></div></div>
    </form>`)}
    ${panel("技能点", `<form id="pointsForm">
      <div class="form-grid">
        <label>额外 SP（0–50000）<input id="careerSp" type="number" min="0" max="50000" value="${esc(data.bonusSp == null ? 0 : data.bonusSp)}"></label>
        <label>额外 TP（0–50000）<input id="careerTp" type="number" min="0" max="50000" value="${esc(data.bonusTp == null ? 0 : data.bonusTp)}"></label>
      </div>
      <div class="form-actions"><small>只改额外点数来源，不改等级基础额度；写入由服务端按 0–50000 复核并审计。</small>
        <div><button class="primary" type="submit" data-points="sp">写入 SP</button><button class="primary" type="submit" data-points="tp">写入 TP</button></div></div>
    </form>
    <form id="resetForm" class="form-divider">
      <div class="form-actions"><small>重置技能点：按当前分支与觉醒重建双技能树，SP/TP 恢复为当前等级的完整额度，已登记的额外点数保留。在线角色会被送回选角。</small>
        <div><button class="danger-button" type="submit">重置技能点</button></div></div>
    </form>`)}
    ${panel("已学技能", data.initialized === false
      ? '<p class="notice">该角色技能树尚未初始化：先进入一次角色再操作。</p>'
      : !skills.length ? '<p class="empty-cart">没有已学技能。</p>'
        : `<div class="table-wrap"><table class="skill-table"><thead><tr><th>技能 ID</th><th>名称</th><th>等级</th></tr></thead><tbody>${skillRows}</tbody></table></div>`)}`;
  bindCareer(selection);
}

function bindCareer(selection) {
  const jobSelect = $("#careerJob");
  if (jobSelect) jobSelect.onchange = () => {
    const job = Number(jobSelect.value);
    const row = careerJobRow(job);
    const branches = row && Array.isArray(row.branches) ? row.branches : [];
    careerForm = { job, branch: branches.length ? Number(branches[0].branch) : 0, awakening: 0 };
    render();
  };
  const branchSelect = $("#careerBranch");
  if (branchSelect) branchSelect.onchange = () => {
    careerForm = { job: Number(jobSelect ? jobSelect.value : selection.job), branch: Number(branchSelect.value), awakening: 0 };
    render();
  };
  const awakeningSelect = $("#careerAwakening");
  if (awakeningSelect) awakeningSelect.onchange = () => {
    careerForm = { ...careerForm, awakening: Number(awakeningSelect.value) };
  };
  const form = $("#careerForm");
  if (form) form.onsubmit = event => { event.preventDefault(); run(submitCareer); };
  const points = $("#pointsForm");
  if (points) points.onsubmit = event => {
    event.preventDefault();
    run(() => submitPoints(event.submitter && event.submitter.dataset.points === "tp" ? "tp" : "sp"));
  };
  const reset = $("#resetForm");
  if (reset) reset.onsubmit = event => { event.preventDefault(); run(submitResetSkills); };
  if ($("#careerKick")) $("#careerKick").onclick = () => run(async () => {
    const value = detail && detail.detail;
    if (!value) return;
    if (!confirmAction([`将把 ${value.account} / ${value.name} 踢回选角。`])) return;
    const result = await GmApi.kick(value.account, value.name);
    reportSuccess("已请求让角色回到选角", result);
    careerDirty = true;
    await loadCareer(true);
  });
}

async function loadCareer(force = false) {
  const value = detail && detail.detail;
  if (!value) { render(); return; }
  const key = characterKey(value);
  if (!force && careerView.key === key && careerView.data && !careerDirty) { render(); return; }
  careerView = { ...careerView, key, loading: true, error: "" };
  render();
  try {
    const data = await GmApi.career(value.account, value.name);
    careerView = { ...careerView, key, data, loading: false, error: "" };
    careerForm = { job: null, branch: null, awakening: null };
    careerDirty = false;
  } catch (error) {
    careerView = { ...careerView, key, data: null, loading: false, error: error.message };
  }
  render();
}

async function submitCareer() {
  const value = detail && detail.detail;
  if (!value || !careerView.data) return;
  const job = Number($("#careerJob").value);
  const branch = Number($("#careerBranch").value);
  const awakening = Number($("#careerAwakening").value);
  const jobRow = careerJobRow(job);
  const branchRow = careerBranchRow(job, branch);
  const stageRow = careerAwakenings(job, branch).find(stage => Number(stage.stage) === awakening);
  const jobName = jobRow ? jobRow.name : "职业 " + job;
  const branchName = branchRow ? branchRow.name : "分支 " + branch;
  const stageName = stageRow ? stageRow.name : (awakening === 0 ? "未觉醒" : awakening + " 觉");
  const changing = job !== Number(careerView.data.job);
  if (!confirmAction([
    `将把 ${value.account} / ${value.name} 的转职写为：${jobName} · ${branchName} · ${stageName}。`,
    changing ? "更换基础职业要求账号离线；在线角色会被服务端拒绝。" : "同职业改分支/觉醒允许在线提交。",
    "写入成功后角色会被送回选角，重新进入才按新职业投影技能、属性与外观。"
  ])) return;
  const result = await GmApi.transfer(value.account, value.name, job, branch, awakening);
  reportSuccess(`已写入转职：${jobName} · ${branchName} · ${stageName}`, result);
  careerDirty = true;
  await loadCareer(true);
  await reloadCharacter();
}

async function submitResetSkills() {
  const value = detail && detail.detail;
  if (!value) return;
  if (!confirmAction([`将重置 ${value.account} / ${value.name} 的技能点。`, "按当前分支与觉醒重建双技能树，SP/TP 恢复为当前等级完整额度；在线角色会被送回选角。"])) return;
  const result = await GmApi.resetSkills(value.account, value.name);
  reportSuccess("已重置技能点", result);
  careerDirty = true;
  await loadCareer(true);
  await reloadCharacter();
}

async function submitPoints(kind) {
  const value = detail && detail.detail;
  if (!value) return;
  const input = kind === "tp" ? $("#careerTp") : $("#careerSp");
  const amount = Number(input ? input.value : "");
  if (!Number.isInteger(amount) || amount < 0 || amount > 50000) { feedback("额外 SP/TP 须为 0–50000 的整数。", true); return; }
  const label = kind === "tp" ? "额外 TP" : "额外 SP";
  if (!confirmAction([`将把 ${value.account} / ${value.name} 的${label}设为 ${amount}。`, "只改额外点数来源，不改等级基础额度。"])) return;
  const result = kind === "tp" ? await GmApi.setTp(value.account, value.name, amount) : await GmApi.setSp(value.account, value.name, amount);
  reportSuccess(`已写入${label} ${amount}`, result);
  careerDirty = true;
  await loadCareer(true);
  await reloadCharacter();
}

/* ───────────────────────── 试衣间 ───────────────────────── */
// 纸娃娃只画时装（0–11）与武器（12），与 AvatarPortraitBuilder 的 SlotTags 一一对应；14–18 的常规装备不参与合成。
// note：该部位「试穿只改图层、纸娃娃肉眼不变化」的原因（卡片右上角徽标 + 面板顶部提示 + 点击原因都取自它）。
// hint：该部位的额外口径说明（不进徽标，只在面板顶部显示）。
const wardrobeSlotDefs = [
  { slot: 0, label: "帽子", tag: "hat avatar" },
  { slot: 1, label: "头发", tag: "hair avatar" },
  { slot: 2, label: "脸部", tag: "face avatar" },
  { slot: 3, label: "上衣", tag: "coat avatar" },
  { slot: 4, label: "下装", tag: "pants avatar" },
  { slot: 5, label: "鞋", tag: "shoes avatar" },
  { slot: 6, label: "胸部", tag: "breast avatar" },
  { slot: 7, label: "腰部", tag: "waist avatar" },
  { slot: 8, label: "皮肤", tag: "skin avatar" },
  { slot: 9, label: "光环", tag: "aurora avatar", alts: ["aura avatar"] },
  { slot: 10, label: "武器装扮", tag: "weapon avatar" },
  {
    slot: 12, label: "武器", tag: "weapon",
    hint: "武器位没有「外观目录」：tag=weapon 返回的是武器物品本身，试穿 = 直接换武器模型（只改预览，不落库）"
  }
];
const wardrobeSlotByTag = Object.fromEntries(wardrobeSlotDefs.map(row => [row.tag, row.slot]));
// 服务端历史 tag 存在别名：早期索引把光环写成 «aura avatar»，与 [aurora graphic effects] 的 aurora avatar 是同一部位。
// 别名并进 tag→槽位表，让「光环」槽位的检索、候选过滤、data-tryon 反查走同一套口径（查询顺序仍以主 tag 为准）。
const wardrobeTagAliases = { "aura avatar": "aurora avatar" };
const wardrobeSlotOf = tag => wardrobeSlotByTag[wardrobeTagAliases[tag] || tag];
for (const [alias, tag] of Object.entries(wardrobeTagAliases)) wardrobeSlotByTag[alias] = wardrobeSlotByTag[tag];
const wardrobeSlotLabel = slot => (wardrobeSlotDefs.find(row => row.slot === Number(slot)) || { label: "槽位 " + slot }).label;
const wardrobeSlotNote = slot => (wardrobeSlotDefs.find(row => row.slot === Number(slot)) || {}).note || "";
// 所有部位（含脸部 slot 2、光环 slot 9）都可以试穿、都可以随「保存外观」写进角色时装栏。
// 旧版本的预览态状态里可能残留 2/9 的项，这里不再剔除：用户切回来就能看到并继续试穿。
const wardrobeSanitizeTryOn = tryOn => ({ ...(tryOn || {}) });
const wardrobeRarity = rarity => rarityNames[Number(rarity)] || "特殊";
// 服务端按整倍最近邻放大（默认 2×，约 150×230）；前端不再用 CSS 把 75×115 硬拉到 4 倍。
const WARDROBE_SCALE = 2;
// 纸娃娃预览的硬超时（毫秒）：超过这个时间没有 PNG 就显示具体错误，而不是一直「正在合成纸娃娃预览…」。
const WARDROBE_TIMEOUT_MS = 3000;
// 跨职业预览：服务端 /portrait?job= 只覆盖「取材职业」（0–15 或 character.lst 里的职业名），
// 不读也不写角色存档；wardrobeView.job 为 null 时跟随角色自身职业。
const WARDROBE_JOB_RANGE = Array.from({ length: 16 }, (_, index) => index);
function wardrobeSelfJob() {
  const appearance = wardrobeView.appearance;
  const job = appearance ? Number(appearance.job) : NaN;
  return Number.isInteger(job) ? job : null;
}
function wardrobeJob() {
  const own = wardrobeSelfJob();
  const picked = wardrobeView.job;
  return picked === null || picked === undefined ? own : Number(picked);
}
function wardrobeCrossJob() {
  const own = wardrobeSelfJob();
  return own !== null && wardrobeView.job !== null && wardrobeView.job !== undefined && Number(wardrobeView.job) !== own;
}

function bindIconFallback(root) {
  (root || document).querySelectorAll(".wardrobe-chip img, .wardrobe-slot img, .wardrobe-fallback img").forEach(image => {
    image.addEventListener("error", () => {
      image.hidden = true;
      const placeholder = image.nextElementSibling;
      if (placeholder) placeholder.hidden = false;
    }, { once: true });
  });
}

function wardrobeMapRow(row, owned) {
  const id = Number(row && row.id);
  // tag 以服务端给的 tag 为准，空缺时回落 equipmentType（[equipment type] 原词），两者都进同一套槽位映射。
  return { id, name: (row && row.name) || "时装 #" + id, tag: (row && (row.tag || row.equipmentType)) || "", equipmentType: (row && row.equipmentType) || "", rarity: Number(row && row.rarity) || 0, owned: owned ? owned.has(id) : Boolean(row && row.owned) };
}

// PVF 里有些时装条目的 [name] 只有反查占位符（如 `name_42700`，真名在客户端字符串表里），
// 直接显示就是「name_42700」。这里统一回落成「物品 #编号」，已拥有区块用服务端解析过的真名。
function wardrobeItemLabel(row) {
  const id = Number(row && row.id) || 0;
  const name = String((row && row.name) || "").trim();
  if (!name || /^name_[0-9]+$/i.test(name) || /^时装 #[0-9]+$/i.test(name)) return "物品 #" + id;
  return name;
}

// 已拥有时装清单：优先用服务端 ownedAvatarItems（真名 / 部位 tag / 槽位 / 稀有度 / 是否穿着中）；
// 老 dll 没有这个字段时，按 ownedAvatars 的编号自建（名字回落「物品 #编号」），保证区块不空转。
function wardrobeOwnedItems(appearance, worn) {
  const wornIds = new Set(Object.values(worn || {}).map(row => Number(row && row.id)).filter(id => id > 0));
  const byId = new Map();
  for (const row of Array.isArray(appearance && appearance.ownedAvatarItems) ? appearance.ownedAvatarItems : []) {
    const id = Number(row && row.id);
    if (!(id > 0)) continue;
    const tag = (row && row.tag) || "";
    const slot = Number.isFinite(Number(row && row.slot)) && Number(row && row.slot) >= 0 ? Number(row.slot) : wardrobeSlotOf(tag);
    byId.set(id, {
      id, name: (row && row.name) || "", tag,
      slot: slot === undefined ? -1 : slot,
      rarity: Number(row && row.rarity) || 0,
      equipped: Boolean(row && row.equipped) || wornIds.has(id)
    });
  }
  for (const raw of (appearance && appearance.ownedAvatars) || []) {
    const id = Number(raw);
    if (!(id > 0) || byId.has(id)) continue;
    const wornRow = Object.values(worn || {}).find(row => Number(row && row.id) === id) || null;
    byId.set(id, {
      id, name: wornRow ? wornRow.name : "", tag: wornRow ? wornRow.tag : "",
      slot: wornRow ? Number(wornRow.slot) : -1, rarity: wornRow ? Number(wornRow.rarity) || 0 : 0,
      equipped: wornIds.has(id)
    });
  }
  return [...byId.values()].sort((a, b) => (a.slot - b.slot) || (a.id - b.id));
}

// 已拥有的排前面（只改界面顺序，不动 /api/items/search 的既有语义），同组内仍按编号升序。
function wardrobeOwnedFirst(rows) {
  return [...rows].sort((a, b) => (b.owned ? 1 : 0) - (a.owned ? 1 : 0) || (a.id - b.id));
}

// 逐槽位候选的并集：先按槽位，再并「全部时装」兜底池与武器，供 data-tryon 反查（同一编号只留一份）。
function wardrobeCandidates() {  const map = new Map();
  for (const rows of Object.values(wardrobeView.slots || {})) for (const row of rows) if (!map.has(row.id)) map.set(row.id, row);
  for (const row of wardrobeView.candidates) if (!map.has(row.id)) map.set(row.id, row);
  for (const row of wardrobeView.weapons) if (!map.has(row.id)) map.set(row.id, row);
  // 二次核对：以服务端 equipmentType（[equipment type] 原词）为准，历史索引把别的部位混进来时按不可用丢弃。
  // 口径统一成「tag 与 equipmentType 落到同一个槽位」才算可用，避免同一件东西被两套分类拉进不同槽位。
  return [...map.values()].filter(row => wardrobeSlotOf(row.tag) !== undefined && (!row.equipmentType || wardrobeSlotOf(row.equipmentType) === wardrobeSlotOf(row.tag)));
}

// 当前展示模式的候选：逐槽位只给选中槽位；「全部时装」给 /api/items/search?tag=g:avatar 的前 200 条兜底视图。
function wardrobeActiveRows() {
  if (wardrobeView.mode === "all") return wardrobeOwnedFirst(wardrobeView.candidates);
  const slot = wardrobeView.activeSlot;
  if (slot === null || slot === undefined) return [];
  const rows = (wardrobeView.slots || {})[slot] || [];
  // 本角色已经拥有的排在最前面并标「已拥有」：已拥有的编号常常落在 items/search 首页 60 条之外，
  // 不排到前面就等于「保存了也找不到」。
  if (rows.length) return wardrobeOwnedFirst(rows);
  // 该部位没有目录候选时，把当前穿着项作为唯一候选显示（服务端 management-appearance 里有 wornAvatar 的场景）。
  const pick = wardrobeEffective(slot);
  return pick ? [pick] : [];
}

function wardrobeRow(id) {
  const numeric = Number(id);
  return wardrobeCandidates().find(row => row.id === numeric) || null;
}

// 每个槽位当前显示谁：试穿优先，其次已拥有（时装栏/武器栏里最靠前的一件）。
function wardrobeEffective(slot, owned) {
  const chosen = wardrobeView.tryOn[slot];
  if (chosen) return { ...chosen, source: "try-on" };
  const worn = (wardrobeView.worn || {})[slot];
  if (worn) return { ...worn, source: "worn" };
  const row = wardrobeCandidates().find(candidate => wardrobeSlotByTag[candidate.tag] === slot && owned.has(candidate.id));
  return row ? { ...row, source: "owned" } : null;
}

// 当前穿着的 0–12 号装备位 + 0–11 号装扮位（试衣间槽位默认显示它，试穿只覆盖被点的部位）。
async function loadWardrobeWorn(appearance) {
  const worn = {};
  const lists = [appearance && appearance.wornAvatars, appearance && appearance.equipment];
  for (const list of lists) {
    for (const gear of Array.isArray(list) ? list : []) {
      const slot = Number(gear && gear.slot);
      const id = Number(gear && gear.id);
      const def = wardrobeSlotDefs.find(row => row.slot === slot);
      if (!def || !(id > 0) || worn[slot]) continue;
      worn[slot] = { id, slot, name: "物品 #" + id, rarity: 0, tag: def.tag, source: "worn" };
    }
  }
  await Promise.all(Object.values(worn).map(async row => {
    try {
      const data = await GmApi.item(row.id);
      row.name = (data && data.name) || row.name;
      row.rarity = Number(data && data.rarity) || 0;
    } catch { /* 模板里没有这件物品时保留占位名，槽位照样显示 id */ }
  }));
  return worn;
}

async function loadWardrobeWeapons(ids) {
  const rows = [];
  for (const id of ids.slice(0, 20)) {
    try {
      const data = await GmApi.item(id);
      rows.push({ id, name: (data && data.name) || "武器外观 #" + id, tag: "weapon", rarity: Number(data && data.rarity) || 0, owned: true });
    } catch {
      rows.push({ id, name: "武器外观 #" + id, tag: "weapon", rarity: 0, owned: true });
    }
  }
  return rows;
}

async function loadWardrobe(force = false) {
  const value = detail && detail.detail;
  if (!value) { $("#content").innerHTML = emptyPanel("请选择账号与角色后打开试衣间。"); return; }
  const key = value.account + "/" + value.name;
  const fresh = force || wardrobeDirty || wardrobeView.key !== key;
  if (!fresh && wardrobeView.appearance && !wardrobeView.error) { renderWardrobe(); return; }
  // 旧状态（刷新前的内存状态 / 旧链接带回来的集合）里可能还有脸部、光环的试穿项：进 state 前统一剔除。
  wardrobeView = { ...wardrobeView, key, loading: true, error: "", tryOn: fresh ? {} : wardrobeSanitizeTryOn(wardrobeView.tryOn), slots: {}, slotErrors: {}, slotTotals: {}, slotTagUsed: {}, candidates: [], portrait: null, portraitError: "", layers: "" };
  renderWardrobe();
  try {
    const appearance = await GmApi.appearance(value.account, value.name);
    const owned = new Set(appearance.ownedAvatars);
    // 跨职业预览时候选也跟着 job 变（服务端 items/search 的 job 参数），但外观数据仍是角色自己的。
    const job = wardrobeJob() === null ? appearance.job : wardrobeJob();
    const worn = await loadWardrobeWorn(appearance);
    const ownedWeapons = await loadWardrobeWeapons(appearance.ownedWeapons);
    // 逐槽位按 tag 拉：/api/items/search 的 pageSize 上限 200，单页 tag=g:avatar 按 id 排序只会把帽子排在前面，
    // 其它部位根本不在第一页里——所以每个槽位用自己的 tag 各查一次（并发 4，别把服务端打满）。
    const defs = wardrobeSlotDefs.filter(def => def.slot !== 12);
    const slots = {};
    const slotErrors = {};
    const slotTotals = {};
    const slotTagUsed = {};
    // 12 号武器位没有「外观」目录（tag=weapon 返回的是武器物品本身），候选用角色武器栏里已拥有的武器外观。
    slots[12] = ownedWeapons;
    slotTotals[12] = ownedWeapons.length;
    let cursor = 0;
    const worker = async () => {
      while (cursor < defs.length) {
        const def = defs[cursor++];
        try {
          // 同一槽位可能有历史别名 tag（光环：主 tag=aurora avatar，别名=aura avatar），按顺序试，取第一个非空结果。
          const queryTags = [def.tag, ...(def.alts || [])];
          let rows = [];
          let total = 0;
          const tried = [];
          for (const tag of queryTags) {
            const found = await GmApi.itemQuery({ tag, job, pageSize: 60, sort: "id" });
            const mapped = (Array.isArray(found && found.items) ? found.items : [])
              .map(row => wardrobeMapRow(row, owned))
              .filter(row => row.id > 0 && wardrobeSlotOf(row.tag) === def.slot);
            const reported = Number(found && found.total) || mapped.length;
            tried.push({ tag, total: reported });
            if (mapped.length) { rows = mapped; total = reported; slotTagUsed[def.slot] = tag; break; }
            rows = mapped;
            total = Math.max(total, reported);
          }
          if (!slotTagUsed[def.slot]) slotTagUsed[def.slot] = def.tag;
          slotTotals[def.slot] = total || rows.length;
          // 自我保护：该槽位本来穿着东西、而目录没有候选时，把穿着项当唯一候选，避免“空列表”错觉。
          slots[def.slot] = rows.length ? rows : worn[def.slot] ? [{ ...worn[def.slot], owned: true, wornFallback: true }] : [];
          if (!rows.length) slotErrors[def.slot] = worn[def.slot]
            ? "目录没有候选，已回落为当前穿着项"
            : tried.map(row => "tag=" + row.tag + " job=" + job + " 返回 " + row.total + " 条").join("；");
        } catch (error) {
          slots[def.slot] = worn[def.slot] ? [{ ...worn[def.slot], owned: true, wornFallback: true }] : [];
          slotTotals[def.slot] = 0;
          slotErrors[def.slot] = "tag=" + def.tag + " job=" + job + " 查询失败：" + error.message;
        }
      }
    };
    await Promise.all(Array.from({ length: Math.min(4, defs.length) }, worker));
    // 兜底视图：保留原来的「全部时装（前 200）」，默认仍然进逐槽位视图。
    const pool = await GmApi.itemQuery({ tag: "g:avatar", job, pageSize: 200, sort: "id" }).catch(() => null);
    const candidates = (Array.isArray(pool && pool.items) ? pool.items : [])
      .map(row => wardrobeMapRow(row, owned))
      .filter(row => row.id > 0 && wardrobeSlotOf(row.tag) !== undefined && (!row.equipmentType || wardrobeSlotOf(row.equipmentType) === wardrobeSlotOf(row.tag)));
    const firstSlot = wardrobeSlotDefs.find(def => def.slot !== 12 && (slots[def.slot] || []).length);
    wardrobeView = {
      ...wardrobeView, appearance, candidates, slots, slotErrors, slotTotals, slotTagUsed, weapons: ownedWeapons, worn,
      // 已拥有区块的数据源（服务端 ownedAvatarItems）；保存后重新走一遍这里，新写入的件数立刻可见。
      ownedItems: wardrobeOwnedItems(appearance, worn),
      activeSlot: firstSlot ? firstSlot.slot : 0, mode: "slot", loading: false, error: ""
    };
    wardrobeDirty = false;
  } catch (error) {
    // 这里必须把整套视图状态清干净（含 slotTotals）：只清一半会让页面停留在「旧数量 + 空候选」的僵尸态，
    // 表现为槽位写着 N 件却每格都「无可显示装扮」，并且「正在合成纸娃娃预览…」永远不结束。
    wardrobeView = {
      ...wardrobeView, appearance: null, candidates: [], slots: {}, slotErrors: {}, slotTotals: {}, slotTagUsed: {},
      weapons: [], worn: {}, ownedItems: [], recentOwned: [], tryOn: {}, portrait: null, portraitError: "", layers: "", loading: false, error: error.message
    };
    if (Number(error && error.status) === 401) { handleUnauthorized(error.message); return; }
  }
  renderWardrobe();
  if (wardrobeView.appearance) await refreshWardrobePortrait();
}

async function refreshWardrobePortrait() {
  const value = detail && detail.detail;
  if (!value || !wardrobeView.appearance) return;
  const ids = Object.values(wardrobeView.tryOn).map(row => row.id).sort((a, b) => a - b);
  wardrobeView.stamp += 1;
  const stamp = wardrobeView.stamp;
  // 跨职业预览：job 只在选了别的职业时带（服务端 ?job=，只改取材，不改角色）。
  const job = wardrobeCrossJob() ? wardrobeView.job : null;
  const url = GmApi.portraitUrl(value.account, value.name, ids, stamp, WARDROBE_SCALE, job);
  try {
    const shot = await Promise.race([
      GmApi.portrait(value.account, value.name, ids, stamp, WARDROBE_SCALE, job),
      // 3 秒硬超时：服务端在排队/卡住时不能让页面永远停在「正在合成纸娃娃预览…」，必须落成具体错误文本。
      new Promise((_, reject) => setTimeout(() => reject(Object.assign(
        new Error("纸娃娃合成超时：3 秒内服务端没有返回 PNG（可能是服务端渲染排队，点「重新合成」重试）"),
        { status: 0, timeout: true })), WARDROBE_TIMEOUT_MS))
    ]);
    // 页面 CSP 是 default-src 'self'，blob: 图会被拦；所以 fetch 只负责拿中文错误原文，
    // 真正给 <img> 的是同源 /api/characters/.../portrait?... 地址。
    if (shot.png) URL.revokeObjectURL(shot.png);
    wardrobeView = shot.png
      ? { ...wardrobeView, portrait: url, portraitError: "", layers: shot.layers }
      : { ...wardrobeView, portrait: null, portraitError: shot.reason || "服务端没有画出任何图层", layers: shot.layers };
  } catch (error) {
    wardrobeView = { ...wardrobeView, portrait: null, portraitError: error.message, layers: "" };
  }
  renderWardrobe();
}

// 脸部 / 光环：点候选卡片进来，只读 /portrait/layers 并把该部位的层高亮出来；
// 这两个槽位不进 tryOn、不触发纸娃娃合成、更不写库（写入存档走 appearance 的 mode=avatar，与这里无关）。
async function openWardrobeLayerPreview(slot, itemId) {
  const numeric = Number(slot);
  const value = detail && detail.detail;
  if (!Number.isFinite(numeric)) return;
  wardrobeView.activeSlot = numeric;
  wardrobeView.mode = "slot";
  if (!value || !wardrobeView.appearance) {
    wardrobeLayerPreview = { slot: numeric, itemId: Number(itemId) || 0, loading: false, error: "还没选中角色：先在「查找登录账号 / 当前管理角色」里选一个角色。", rows: [], notes: [], hit: 0 };
    feedback("还没选中角色，无法查看图层预览。", true);
    renderWardrobe();
    return;
  }
  wardrobeLayerPreview = { slot: numeric, itemId: Number(itemId) || 0, loading: true, error: "", rows: [], notes: [], hit: 0 };
  feedback(`${wardrobeSlotLabel(numeric)}不参与试穿，正在读取图层（/portrait/layers）…`);
  renderWardrobe();
  wardrobeView.stamp += 1;
  const job = wardrobeCrossJob() ? wardrobeView.job : null;
  try {
    const data = await GmApi.layers(value.account, value.name, [], wardrobeView.stamp, WARDROBE_SCALE, job);
    const rows = Array.isArray(data && data.layers) ? data.layers : [];
    // 服务端的层位：脸部就是 2，光环在 SlotTags 里被并到 11（aurora 系列统一画在 11）。
    const hit = rows.filter(row => Number(row.slot) === numeric || (numeric === 9 && Number(row.slot) === 11));
    wardrobeLayerPreview = {
      slot: numeric, itemId: Number(itemId) || 0, loading: false, error: "", rows, notes: (data && data.notes) || [], hit: hit.length
    };
    feedback(`${wardrobeSlotLabel(numeric)}图层：共 ${rows.length} 层，本部位 ${hit.length} 层${hit.length ? "（已在清单里高亮）" : "（当前外观没有这一层：先在游戏里穿上，或看右侧层清单确认它落在第几层）"}`);
  } catch (error) {
    wardrobeLayerPreview = { slot: numeric, itemId: Number(itemId) || 0, loading: false, error: error.message, rows: [], notes: [], hit: 0 };
    feedback(`${wardrobeSlotLabel(numeric)}图层预览失败：${error.message}`, true);
  }
  renderWardrobe();
}

function closeWardrobeLayerPreview() {
  wardrobeLayerPreview = null;
  renderWardrobe();
}

// 试衣间顶部下拉之外的显式入口：直接点账号 / 角色切换，切完立刻按新角色重拉外观与纸娃娃。
async function selectWardrobeAccount(id) {
  const select = $("#accounts");
  if (!select) return;
  select.value = String(id);
  storeValue(ACCOUNT_STORE, String(id));
  wardrobeDirty = true;
  await loadCharacters();
  await loadWardrobe(true);
}

async function selectWardrobeCharacter(id) {
  const select = $("#characters");
  if (!select) return;
  select.value = String(id);
  wardrobeDirty = true;
  await loadDetail();
  await loadWardrobe(true);
}

function tryOnItem(id, hintTag) {
  const row = wardrobeRow(id);
  if (!row) { feedback("没有找到该物品的候选记录，请点「更新当前页」后重试。", true); return; }
  // 所有部位一律同样的路径：按 tag 定槽位 → 写入 tryOn → 重画候选 → 重新合成纸娃娃。
  const slot = wardrobeSlotOf(row.tag || hintTag || "");
  wardrobeView.activeSlot = slot;
  wardrobeView.mode = "slot";
  wardrobeView.tryOn = { ...wardrobeView.tryOn, [slot]: { id: row.id, name: row.name, rarity: row.rarity, owned: row.owned, tag: row.tag } };
  feedback(`试穿 ${wardrobeSlotLabel(slot)}：${row.name} #${row.id}（只在服务端内存合成预览，不落库；点「保存外观」才写入时装栏）`);
  renderWardrobe();
  return refreshWardrobePortrait();
}

// 「已拥有时装」区块里的点击：只做预览试穿（写进 tryOn、重画纸娃娃），不写库。
// 已拥有的编号可能不在当前槽位候选列表里（items/search 一页 60 条），所以这里直接用服务端解析过的条目。
function tryOnOwnedItem(id) {
  const numeric = Number(id);
  const item = (wardrobeView.ownedItems || []).find(row => Number(row.id) === numeric) || null;
  if (!item) { feedback("没有找到这件时装的记录，请点「更新当前页」后重试。", true); return; }
  const slot = Number(item.slot) >= 0 ? Number(item.slot) : wardrobeSlotOf(item.tag);
  if (slot === undefined || slot === null || Number(slot) < 0) {
    feedback("服务端没有解析出这件时装的部位（PVF 里可能缺 [equipment type]），暂时无法试穿。", true);
    return;
  }
  wardrobeView.activeSlot = Number(slot);
  wardrobeView.mode = "slot";
  wardrobeView.tryOn = {
    ...wardrobeView.tryOn,
    [slot]: { id: item.id, name: wardrobeItemLabel(item), rarity: item.rarity, owned: true, tag: item.tag || (wardrobeSlotDefs.find(row => row.slot === Number(slot)) || {}).tag }
  };
  feedback(`试穿 ${wardrobeSlotLabel(slot)}：${wardrobeItemLabel(item)} #${item.id}（已拥有 · 只做预览，不写库）`);
  renderWardrobe();
  return refreshWardrobePortrait();
}

function clearWardrobeSlot(slot) {  const numeric = Number(slot);
  if (!(numeric in wardrobeView.tryOn)) { feedback(`槽位「${wardrobeSlotLabel(numeric)}」当前没有试穿项。`); return; }
  const next = { ...wardrobeView.tryOn };
  delete next[numeric];
  wardrobeView.tryOn = next;
  feedback(`已撤销 ${wardrobeSlotLabel(numeric)} 的试穿`);
  renderWardrobe();
  return refreshWardrobePortrait();
}

function clearWardrobeTryOn() {
  wardrobeView.tryOn = {};
  feedback("已清空试穿，预览恢复当前外观。");
  renderWardrobe();
  return refreshWardrobePortrait();
}

// 点部位槽位只切换候选列表（不再顺手撤销试穿：撤销走候选区上方的「撤销该部位试穿」）。
function selectWardrobeSlot(slot) {
  const numeric = Number(slot);
  if (!Number.isFinite(numeric)) return;
  wardrobeView.activeSlot = numeric;
  wardrobeView.mode = "slot";
  renderWardrobe();
}

function selectWardrobeMode(mode) {
  wardrobeView.mode = mode === "all" ? "all" : "slot";
  renderWardrobe();
}

async function loadWardrobeAudit() {
  try {
    const data = await GmApi.audit(100);
    const rows = (data && Array.isArray(data.items) ? data.items : [])
      .filter(row => String(row.action || "").startsWith("appearance"));
    wardrobeView = { ...wardrobeView, auditRows: rows.slice(0, 8) };
  } catch {
    wardrobeView = { ...wardrobeView, auditRows: [] };
  }
  renderWardrobe();
}

async function submitWardrobe() {
  const value = detail && detail.detail;
  const appearance = wardrobeView.appearance;
  if (!value || !appearance) { feedback("还没有读到角色外观，请先点「更新当前页」。", true); return; }
  const chosen = Object.values(wardrobeView.tryOn).filter(row => row.tag !== "weapon");
  if (!chosen.length) {
    feedback("没有可写入的时装：请先在右侧点选至少一件时装。武器只做预览，服务端没有「更换武器外观」的写接口。", true);
    return;
  }
  const lines = [
    `将把 ${value.account} / ${value.name} 的时装栏写入 ${chosen.length} 件时装：`,
    chosen.map(row => `· ${row.name} #${row.id}${row.owned ? "（已拥有）" : "（未解锁，本次会发放到时装栏）"}`).join("\n"),
    `角色 #${appearance.characterId} · 存档版本 ${appearance.revision}；账号在线时服务端会拒绝。`
  ];
  if (!confirmAction(lines)) return;
  // 保存前先记下已拥有的编号：必须放在发请求之前，否则中途若有刷新把 appearance 换掉，
  // 差集就会是空的，「刚写入高亮」永远不会触发（用户看到的就是"存了但没反应"）。
  const before = new Set(((wardrobeView.appearance && wardrobeView.appearance.ownedAvatars) || []).map(Number));
  const result = await GmApi.saveAppearance({
    account: value.account, name: value.name,
    characterId: appearance.characterId, revision: appearance.revision,
    avatarIds: chosen.map(row => row.id)
  });
  const granted = result && typeof result === "object" ? Number(result.granted) || 0 : 0;
  const skipped = result && typeof result === "object" ? Number(result.skippedAvatars) || 0 : 0;
  const changed = Boolean(result && typeof result === "object" && result.changed);
  // 重新读取外观（appearance + ownedAvatarItems + 逐槽位候选），让「已拥有」区块立刻反映刚才那一次写入；
  // 这里走 loadWardrobe(true) 而不是只 render，否则页面会停在保存前的快照上（用户看到的正是这个）。
  wardrobeDirty = true;
  wardrobeView = { ...wardrobeView, savedAt: new Date().toLocaleString("zh-CN", { hour12: false }) };
  // 重新读取外观（appearance + ownedAvatarItems + 逐槽位候选），让「已拥有」区块立刻反映刚才那一次写入；
  // 这里走 loadWardrobe(true) 而不是只 render，否则页面会停在保存前的快照上（用户看到的正是这个）。
  await loadWardrobe(true);
  const after = wardrobeView.appearance;
  const afterItems = Array.isArray(wardrobeView.ownedItems) ? wardrobeView.ownedItems : [];
  const added = afterItems.filter(row => !before.has(Number(row.id))).map(row => Number(row.id));
  const total = after ? after.ownedAvatars.length : afterItems.length;
  toast(`已写入时装栏：新增 ${granted} 件 · 当前共 ${total} 件${skipped ? `（跳过 ${skipped} 件）` : ""}${changed ? "" : "（本批已全部拥有，未产生改动）"}`);
  if (added.length) {
    wardrobeView.recentOwned = added;
    if (page === "wardrobe") renderWardrobe();
    setTimeout(() => {
      wardrobeView.recentOwned = [];
      if (page === "wardrobe" && wardrobeView.appearance) renderWardrobe();
    }, 2000);
  }
  await reloadCharacter();
  await loadWardrobeAudit();
}

function renderWardrobe() {
  if (!detail) { $("#content").innerHTML = emptyPanel("请选择账号与角色后打开试衣间。"); return; }
  const value = detail.detail;
  const view = wardrobeView;
  const appearance = view.appearance;
  const owned = new Set(appearance ? appearance.ownedAvatars : []);
  const rows = wardrobeCandidates();
  const tryOnIds = Object.values(view.tryOn).map(row => row.id);
  const missingPacks = /ImagePacks2/i.test(view.portraitError || "");
  const portraitError = !view.portraitError ? ""
    : missingPacks ? "纸娃娃不可用：服务器未装 ImagePacks2（已切图标视图）"
      : `纸娃娃不可用：${view.portraitError}（已切图标视图）`;

  // 服务端的中文错误原文必须显著露出来（例如「账号在线或正在处理其他操作，请退出整个账号后再解锁外观」）：
  // 以前这里吞掉错误，页面只剩「角色 #-- / 空槽位 / 0 条」的僵尸态，看不出到底哪里失败。
  const loadError = view.error
    ? `<div class="wardrobe-error" role="alert"><strong>试衣间加载失败：</strong><span>${esc(view.error)}</span>
        <button type="button" class="quiet" data-wardrobe-act="refresh">重试</button></div>`
    : "";
  // 可点选的账号 / 角色入口：默认选择走「有角色的账号 + 第一个角色」，这里再给一排手动切换按钮，
  // 避免顶部下拉没选中时整页只剩「--」（前端请求的端点本身是对的，问题在选择与错误吞掉）。
  const currentAccount = String(value.account || "");
  const currentName = String(value.name || "");
  const accountChips = (accountRows || []).map(row => `<button type="button" class="quiet${String(row.id) === currentAccount ? " active" : ""}" data-wardrobe-account="${esc(row.id)}">${esc(row.loginName)} · ${esc(Number(row.characters) || 0)} 角色</button>`).join("");
  const characterChips = (characterRows || []).map(row => `<button type="button" class="quiet${String(row.name) === currentName ? " active" : ""}" data-wardrobe-character="${esc(row.id)}">${esc(row.name)} · Lv.${esc(row.level)}</button>`).join("");
  const targetPicker = `<div class="wardrobe-targets"><span class="muted">账号</span>${accountChips || '<span class="muted">还没有账号</span>'}
    <span class="muted">角色</span>${characterChips || '<span class="muted">该账号没有角色</span>'}</div>`;

  // 已拥有时装：角色时装栏里真实拥有的那些（服务端 ownedAvatarItems 已解析真名 / 部位 / 稀有度）。
  // 这块是「保存后看不到」的正面解药：已拥有的编号大多落在 items/search 各槽位首页 60 条之外，
  // 光靠候选列表永远看不到刚写进去的那几件。点一件只做预览试穿（写 tryOn），不写库。
  const ownedItems = Array.isArray(view.ownedItems) ? view.ownedItems : [];
  const recentOwned = new Set((view.recentOwned || []).map(Number));
  const ownedGroups = new Map();
  for (const item of ownedItems) {
    const slot = Number.isFinite(Number(item.slot)) && Number(item.slot) >= 0 ? Number(item.slot) : -1;
    if (!ownedGroups.has(slot)) ownedGroups.set(slot, []);
    ownedGroups.get(slot).push(item);
  }
  const ownedBody = ownedItems.length
    ? [...ownedGroups.entries()].sort((a, b) => a[0] - b[0]).map(([slot, items]) => `<div class="wardrobe-owned-group">
      <p class="wardrobe-owned-head"><strong>${esc(slot >= 0 ? wardrobeSlotLabel(slot) : "未识别部位")}</strong><span class="muted">${items.length} 件</span></p>
      <div class="wardrobe-owned-row">${items.map(item => {
        const label = wardrobeItemLabel(item);
        const recent = recentOwned.has(Number(item.id));
        const equipped = item.equipped;
        return `<button type="button" class="wardrobe-owned-chip rarity-${esc(item.rarity || 0)}${equipped ? " equipped" : ""}${recent ? " recent" : ""}" data-owned-preview="${esc(item.id)}" title="${esc(label)} · #${esc(item.id)} · ${esc(wardrobeSlotLabel(slot))}${equipped ? " · 穿着中" : ""}${recent ? " · 刚写入" : ""}">
          <span class="table-icon"><img src="${esc(GmApi.iconUrl(item.id))}" loading="lazy" alt=""><span class="icon-placeholder" hidden>无图</span></span>
          <span>${esc(label)}</span>
          <small>#${esc(item.id)} · ${equipped ? "穿着中" : "已拥有"}${recent ? " · 刚写入" : ""}</small>
        </button>`;
      }).join("")}</div>
    </div>`).join("")
    : '<p class="empty-cart">这件角色还没有任何时装（或者服务端还没解析出 ownedAvatarItems，点「更新当前页」重试）。</p>';
  const ownedPanel = panel(`已拥有时装（${ownedItems.length} 件）`,
    `<p class="notice">角色时装栏的真实内容，来自 <code>management-appearance</code> 的 <code>ownedAvatarItems</code>（真名 / 部位由服务端解析）。
      点一件只做预览试穿，不写库；要写进角色请在「部位槽位」里选好后点「保存外观」。刚写入的会高亮 2 秒。</p>
      ${ownedBody}`, false);

  const slotCells = wardrobeSlotDefs.map(def => {
    const pick = wardrobeEffective(def.slot, owned);
    const selected = Number(view.activeSlot) === def.slot;
    const count = ((view.slots || {})[def.slot] || []).length;
    // 目录 0 条但该部位当前有穿着项时（例如武器位没有外观目录），把穿着项算作 1 条候选，
    // 避免"空列表"错觉：槽位显示总数与已载入条数保持一致。
    const total = Number((view.slotTotals || {})[def.slot]) || count || (pick ? 1 : 0);
    const badge = !pick ? '<span class="muted">未选择</span>'
      : pick.source === "try-on"
        ? `<span class="pill">试穿中</span>${pick.owned ? "" : ' <span class="pill danger">未解锁</span>'}`
        : pick.source === "worn" ? '<span class="pill">穿着中</span>'
          : '<span class="pill">已拥有</span>';
    const art = pick
      ? `<span class="table-icon"><img src="${esc(GmApi.iconUrl(pick.id))}" loading="lazy" alt=""><span class="icon-placeholder" hidden>无图</span></span>`
      : '<span class="table-icon"><span class="icon-placeholder">空</span></span>';
    return `<button type="button" class="wardrobe-slot${selected ? " active" : ""}${pick && pick.source === "try-on" ? " trying" : ""}" data-wardrobe-slot="${def.slot}" title="点击查看「${def.label}」的可试穿时装（目录 ${total} 件，已载入 ${count} 件）">
      <span class="slot-label">${esc(def.label)} · ${esc(total)} 件</span>
      ${art}
      <strong class="rarity-${esc(pick ? pick.rarity : 0)}" title="${esc(pick ? wardrobeRarity(pick.rarity) : "空槽位")}">${esc(pick ? pick.name : "—")}</strong>
      <small>${pick ? "#" + esc(pick.id) : "无可显示装扮"}</small>
      ${badge}
    </button>`;
  }).join("");

  const activeRows = wardrobeActiveRows();
  const activeDef = view.mode === "all" ? null : wardrobeSlotDefs.find(def => def.slot === Number(view.activeSlot));
  const activeError = activeDef ? ((view.slotErrors || {})[view.activeSlot] || "") : "";
  const chips = activeRows.length
    ? activeRows.map(row => {
      const slot = wardrobeSlotByTag[row.tag];
      const active = view.tryOn[slot] && view.tryOn[slot].id === row.id;
      const icon = `<span class="table-icon"><img src="${esc(GmApi.iconUrl(row.id))}" loading="lazy" alt=""><span class="icon-placeholder" hidden>无图</span></span>`;
      const tail = `${esc(wardrobeSlotLabel(slot))}${row.owned ? " · 已拥有" : " · 未解锁"}${row.wornFallback ? " · 当前穿着" : ""}`;
      return `<button type="button" class="wardrobe-chip rarity-${esc(row.rarity)}${active ? " active" : ""}${row.owned ? " owned" : ""}" data-tryon="${esc(row.id)}" title="${esc(wardrobeRarity(row.rarity))} · ${esc(wardrobeSlotLabel(slot))} · #${esc(row.id)}">
        ${icon}
        <span>${esc(wardrobeItemLabel(row))}</span>
        <small>${tail}</small>
      </button>`;
    }).join("")
    : `<p class="empty-cart">${
      view.mode === "all"
        ? `没有检索到该职业的时装候选（/api/items/search?tag=g:avatar&job=${esc(wardrobeJob() === null ? "-" : wardrobeJob())} 返回 0 条）。`
        : `「${esc(activeDef ? activeDef.label : "未选槽位")}」没有候选：/api/items/search?tag=${esc(activeDef ? activeDef.tag : "-")}&job=${esc(wardrobeJob() === null ? "-" : wardrobeJob())} 返回 0 条${activeError ? `（${esc(activeError)}）` : ""}。换一个部位，或切到「全部时装（前 200）」看看。`
    }</p>`;

  const noteHint = activeDef && (activeDef.note || activeDef.hint)
    ? `<p class="wardrobe-note-hint">
      <strong>口径</strong>
      <span>${esc(activeDef.note || activeDef.hint)}</span>
    </p>` : "";

  const chipTools = `<div class="wardrobe-chip-tools">
    <button type="button" class="quiet${view.mode === "slot" ? " active" : ""}" data-wardrobe-mode="slot">按部位：${esc(activeDef ? activeDef.label : (wardrobeSlotLabel(view.activeSlot)))}（${esc(((view.slots || {})[view.activeSlot] || []).length)}）</button>
    <button type="button" class="quiet${view.mode === "all" ? " active" : ""}" data-wardrobe-mode="all">全部时装（前 200）</button>
    ${view.mode === "slot" && view.tryOn[view.activeSlot] ? '<button type="button" class="quiet" data-wardrobe-act="clear-slot">撤销该部位试穿</button>' : ""}
    <span class="muted">${activeDef ? `tag <code>${esc(activeDef.tag)}</code> · job ${esc(wardrobeJob() === null ? "-" : wardrobeJob())} · 目录 ${esc((view.slotTotals || {})[view.activeSlot] || activeRows.length)} 件 / 已载入 ${esc(activeRows.length)} 条${activeError ? " · " + esc(activeError) : ""}` : `按 id 排序，已载入前 ${esc(activeRows.length)} 条`}</span>
  </div>`;

  const stage = view.portrait
    ? `<img class="wardrobe-portrait" src="${esc(view.portrait)}" alt="${esc(value.name)} 的纸娃娃预览">`
    : portraitError
      ? `<div class="wardrobe-fallback">${(tryOnIds.length ? rows.filter(row => tryOnIds.includes(row.id)) : rows.filter(row => owned.has(row.id)))
        .slice(0, 12).map(row => `<span class="table-icon" title="${esc(row.name)}"><img src="${esc(GmApi.iconUrl(row.id))}" loading="lazy" alt=""><span class="icon-placeholder" hidden>无图</span></span>`).join("")
        || '<span class="muted">暂无可显示装扮</span>'}</div>`
      : view.error
        // appearance 都没取到时，纸娃娃不可能出图：把具体原因直接写在预览区，不要停留在「正在合成」。
        ? `<div class="wardrobe-fallback">纸娃娃不可用：${esc(view.error)}</div>`
        : (!view.key && !view.loading)
          // 登录后要靠自动选中的第一个角色才有人物：detail 还没到之前不要停在「正在合成」，给一句能看懂的状态。
          ? '<p class="empty-cart">还没选中角色：等账号/角色加载完成后会自动加载试衣间，也可以在上方手动选一个角色。</p>'
          : '<p class="empty-cart">正在合成纸娃娃预览…</p>';

  const tryOnText = Object.entries(view.tryOn).length
    ? Object.entries(view.tryOn).sort((a, b) => Number(a[0]) - Number(b[0]))
      .map(([slot, row]) => `${wardrobeSlotLabel(slot)}：${row.name} #${row.id}`).join(" · ")
    : "未试穿，预览为角色当前外观";

  const auditRows = view.auditRows.length
    ? `<div class="table-wrap"><table><thead><tr><th>时间</th><th>操作人</th><th>账号 / 角色</th><th>动作</th><th>结果</th><th>状态</th></tr></thead><tbody>${
      view.auditRows.map(row => `<tr><td>${esc(row.at)}</td><td>${esc(row.operator)}</td><td>${esc(row.characterId)}</td><td><code>${esc(row.action)}</code></td><td>${esc(row.command)}</td><td>${row.ok ? "成功" : "失败"}</td></tr>`).join("")
    }</tbody></table></div>`
    : '<p class="empty-cart">还没有 appearance-* 审计记录；写入成功后这里会立刻出现一行。</p>';

  const meta = [
    `角色 #${esc(appearance ? appearance.characterId : "-")}`,
    `存档版本 ${esc(appearance ? appearance.revision : "-")}`,
    `职业 ${esc(appearance ? appearance.job : "-")}${wardrobeCrossJob() ? "（预览 " + esc(wardrobeView.job) + "）" : ""}`,
    `时装容量 ${esc(appearance ? appearance.avatarCapacity : "-")}`,
    `已拥有时装 ${esc(appearance ? appearance.ownedAvatars.length : 0)} 件`,
    view.layers ? `图层 ${esc(view.layers)}` : ""
  ].filter(Boolean).join(" · ");

  const jobOptions = [`<option value=""${view.job === null || view.job === undefined ? " selected" : ""}>跟随角色职业（${wardrobeSelfJob() === null ? "-" : wardrobeSelfJob()}）</option>`]
    .concat(WARDROBE_JOB_RANGE.map(n => `<option value="${n}"${Number(view.job) === n ? " selected" : ""}>职业 ${n}${wardrobeSelfJob() === n ? " · 角色职业" : ""}</option>`)).join("");
  const jobSelect = `<p class="wardrobe-job"><label for="wardrobeJob">职业预览</label>
    <select id="wardrobeJob">${jobOptions}</select>
    <span class="muted">只改纸娃娃取材与候选（?job=），不读也不写角色存档</span></p>`;
  const jobBanner = wardrobeCrossJob()
    ? `<p class="notice wardrobe-job-warn">当前为跨职业预览：取材用 job=${esc(view.job)}，玩家实际外观仍按自身职业 job=${esc(wardrobeSelfJob())}；试穿与保存都不改存档。</p>`
    : "";

  // 脸部 / 光环的图层预览面板：只列层清单并高亮本部位，不参与试穿、不写库。
  const layerPreviewPanel = wardrobeLayerPreview ? (() => {
    const previewSlot = Number(wardrobeLayerPreview.slot);
    const def = wardrobeSlotDefs.find(row => row.slot === previewSlot) || {};
    const slotTag = previewSlot === 9 ? "aurora avatar（服务端层位 11）" : (def.tag || "-");
    const isHit = row => Number(row.slot) === previewSlot || (previewSlot === 9 && Number(row.slot) === 11);
    const body = wardrobeLayerPreview.loading
      ? '<p class="empty-cart">正在读取图层清单…</p>'
      : wardrobeLayerPreview.error
        ? `<p class="notice danger">图层预览失败：${esc(wardrobeLayerPreview.error)}</p>`
        : wardrobeLayerPreview.rows.length
          ? `<div class="table-wrap"><table><thead><tr><th>层位</th><th>物品</th><th>来源</th><th>图层文件</th><th>z</th><th>像素</th></tr></thead><tbody>${
            wardrobeLayerPreview.rows.map(row => `<tr class="${isHit(row) ? "layer-hit" : ""}"><td>${esc(row.slot)}</td><td>#${esc(row.itemId)}${isHit(row) ? ' <span class="pill">本部位</span>' : ""}</td><td>${esc(row.source || "-")}</td><td><code>${esc(row.img || "-")}</code></td><td>${esc(row.z)}</td><td>${row.drawn ? "已解出像素" : esc(row.note || "无像素")}</td></tr>`).join("")
          }</tbody></table></div>`
          : '<p class="empty-cart">服务端返回 0 层。</p>';
    const notes = Array.isArray(wardrobeLayerPreview.notes) && wardrobeLayerPreview.notes.length
      ? `<p class="notice">${esc(wardrobeLayerPreview.notes.join(" · "))}</p>` : "";
    const picked = wardrobeLayerPreview.itemId ? wardrobeRow(wardrobeLayerPreview.itemId) : null;
    const pickedHint = picked
      ? `<p class="notice">点选的候选人：<strong>${esc(picked.name)}</strong> #${esc(picked.id)}（${esc(def.label || previewSlot)}）— 合成时会落在第 ${esc(previewSlot)} 层${wardrobeLayerPreview.hit ? "" : "；当前外观里没有这一层，所以下表没有高亮行（角色没戴该部位）"}。</p>`
      : "";
    return panel(`图层预览 · ${esc(def.label || previewSlot)}（只读）`,
      `<p class="notice">这里读 <code>/api/characters/{account}/{name}/portrait/layers</code>（tag <code>${esc(slotTag)}</code>），只列层清单、不写进试穿集合，也不会存进角色。</p>
      ${pickedHint}${body}${notes}
      <div class="wardrobe-actions"><button type="button" class="quiet" data-wardrobe-act="close-layer">收起图层预览</button></div>`, false);
  })() : "";

  $("#content").innerHTML = `
    <div class="catalog-banner">
      <div><p class="eyebrow">WARDROBE</p><h2>试衣间</h2><p>纸娃娃预览走 <code>/api/characters/{account}/{name}/portrait?tryOn=…</code>（只改内存，不落库）；「保存外观」调 <code>POST /api/characters/appearance</code>（mode=avatar，带 confirm 与审计）。</p></div>
      <span class="library-count">${number(activeRows.length)}<small>${esc(activeDef ? activeDef.label + "可试穿" : "全部")}</small></span>
    </div>
    ${loadError}${targetPicker}
    <div class="wardrobe-layout">
      <div class="wardrobe-preview">${panel("纸娃娃预览", `<p class="notice">${esc(meta)}</p>
        ${jobSelect}${jobBanner}
        <div class="wardrobe-stage">${stage}</div>
        ${portraitError ? `<p class="notice danger">${esc(portraitError)}</p>` : ""}
        <p class="wardrobe-tryon">${esc(tryOnText)}</p>
        <div class="wardrobe-actions">
          <button type="button" class="quiet" data-wardrobe-act="clear">清空试穿</button>
          <button type="button" class="quiet" data-wardrobe-act="refresh">重新合成</button>
          <button type="button" class="quiet" data-wardrobe-act="layers">查看图层清单</button>
        </div>`, false)}</div>
      <div class="wardrobe-slots-panel">${panel("部位槽位", `<div class="wardrobe-slots">${slotCells}</div>
        <div class="wardrobe-save">
          <button type="button" id="wardrobeSave" class="primary">保存外观</button>
          <span class="muted">${view.savedAt ? "上次写入：" + esc(view.savedAt) : "把试穿里的时装写入角色时装栏（未拥有的会解锁发放）"}</span>
        </div>
        <p class="notice">点部位槽位切换候选（每个部位按自己的 tag 单独检索）；点候选即时试穿；撤销用候选区上方的按钮，或「清空试穿」全部撤销。</p>`, false)}</div>
      <div class="wardrobe-candidates">${panel(activeDef ? `可试穿时装 · ${activeDef.label}（${activeRows.length} 条）` : `全部时装（前 200 · ${activeRows.length} 条）`,
        `${noteHint}${chipTools}<div class="wardrobe-chip-row">${chips}</div>`, false)}</div>
    </div>
    ${ownedPanel}
    ${layerPreviewPanel}
    ${panel("最近外观写入（/api/audit）", auditRows, false)}`;
  bindIconFallback($("#content"));
}

function renderShell() {
  document.body.dataset.page = page;
  document.querySelectorAll("#nav button").forEach(button => button.classList.toggle("active", button.dataset.page === page));
  const title = PAGES[page] || page;
  $("#pageTitle").textContent = title;
  $("#pageHeading").textContent = title;
}

function render() {
  renderShell();
  if (page === "catalog") renderCatalog();
  else if (page === "audit") renderAudit();
  else if (page === "inventory") renderInventory();
  else if (page === "mailbox") renderMailbox();
  else if (page === "quests") renderQuests();
  else if (page === "career") renderCareer();
  else if (page === "wardrobe") renderWardrobe();
  else if (page === "register") renderRegisterPolicy();
  else renderOverview();
  labelTableCells($("#content"));
}

// 手机端表格要变成「每行 = label / value 两列」的卡片：CSS 用 td::before{content:attr(data-label)} 出标签。
// 12 张表的 <td> 各写一遍 data-label 太脆，这里在每次渲染后统一按表头补一遍（幂等）。
function labelTableCells(root) {
  if (!root) return;
  root.querySelectorAll("table").forEach(table => {
    const heads = [...table.querySelectorAll("thead th")].map(th => (th.textContent || "").replace(/\s+/g, " ").trim());
    if (!heads.length) return;
    table.querySelectorAll("tbody tr").forEach(row => {
      [...row.children].forEach((cell, index) => {
        const label = heads[index] || "";
        if (label && !cell.dataset.label) cell.dataset.label = label;
      });
    });
  });
}

function setNavOpen(open) {
  const next = Boolean(open);
  document.body.classList.toggle("nav-open", next);
  const toggle = $("#navToggle");
  if (toggle) toggle.setAttribute("aria-expanded", next ? "true" : "false");
  const mask = $("#navMask");
  if (mask) mask.hidden = !next;
}

function navIsOpen() { return document.body.classList.contains("nav-open"); }

async function refreshActiveReadView() {
  if (page === "inventory") await loadInventory(true);
  else if (page === "mailbox") await loadMailbox(true);
  // 「更新当前页」必须强刷：已拥有区块、槽位候选、纸娃娃都要按服务端最新外观重算，
  // 否则刚写入/移除的时装在这块里看不到（force=true 会跳过 key 缓存判断）。
  else if (page === "wardrobe") await loadWardrobe(true);
}

async function switchPage(next) {
  if (!PAGES[next]) return;
  page = next;
  renderShell();
  if (page === "catalog" && !catalog.searched) await searchItems(0);
  else if (page === "audit") {
    audit = await GmApi.audit(100);
    render();
  } else if (page === "inventory") {
    render();
    await loadInventory();
  } else if (page === "mailbox") {
    render();
    await loadMailbox();
  } else if (page === "quests") {
    render();
    await loadQuests();
  } else if (page === "career") {
    render();
    await loadCareer();
  } else if (page === "wardrobe") {
    render();
    await loadWardrobe(true);
    await loadWardrobeAudit();
  } else if (page === "register") {
    render();
    await loadRegisterPolicy(true);
  } else render();
}

async function refreshCurrent() {
  feedback("");
  await loadStatus();
  if (page === "catalog") {
    await searchItems(catalog.searched ? catalog.offset : 0);
    return;
  }
  if (page === "audit") {
    audit = await GmApi.audit(100);
    render();
    return;
  }
  if (page === "register") {
    await loadRegisterPolicy(true);
    return;
  }
  if (page === "inventory") {
    await loadInventory(true);
    return;
  }
  if (page === "mailbox") {
    await loadMailbox(true);
    return;
  }
  if (page === "quests") {
    await loadQuests(true);
    return;
  }
  if (page === "career") {
    await loadCareer(true);
    return;
  }
  if (page === "wardrobe") {
    await loadWardrobe(true);
    await loadWardrobeAudit();
    return;
  }
  await loadAccounts();
  render();
}

function bindShell() {
  $("#nav").addEventListener("click", event => {
    const button = event.target.closest("[data-page]");
    if (!button || button.disabled) return;
    run(() => switchPage(button.dataset.page));
  });
  $("#accountSearchForm").onsubmit = event => {
    event.preventDefault();
    run(async () => { await loadAccounts(); await refreshActiveReadView(); render(); });
  };
  $("#accounts").onchange = () => run(async () => { await loadCharacters(); await refreshActiveReadView(); render(); });
  $("#characters").onchange = () => run(async () => { await loadDetail(); await refreshActiveReadView(); render(); });
  $("#refresh").onclick = () => run(refreshCurrent);
  $("#syncNow").onclick = () => run(refreshCurrent);
  $("#floatingRefresh").onclick = () => run(refreshCurrent);
  // 手机/平板：左侧栏变抽屉（汉堡开关、点遮罩关闭、Esc 关闭、切页自动收起）。
  $("#navToggle").onclick = () => setNavOpen(!navIsOpen());
  $("#navMask").onclick = () => setNavOpen(false);
  $("#nav").addEventListener("click", event => {
    if (event.target.closest("button[data-page]")) setNavOpen(false);
  });
  window.addEventListener("resize", () => { if (window.innerWidth > 900 && navIsOpen()) setNavOpen(false); });
  $("#dismissFeedback").onclick = () => feedback("");
  $("#theme").onclick = () => {
    document.documentElement.dataset.theme = document.documentElement.dataset.theme === "dark" ? "light" : "dark";
    localStorage.setItem("gm100.theme", document.documentElement.dataset.theme);
  };
  $("#autoSync").onclick = () => {
    autoSync = !autoSync;
    $("#autoSync").textContent = "心跳：" + (autoSync ? "开" : "关");
    $("#autoSync").setAttribute("aria-pressed", String(autoSync));
    setSync(autoSync ? "心跳已开启 · 等待下一次探测" : "心跳已暂停");
  };
  document.addEventListener("click", event => {
    // 各部位一律「点候选 = 试穿」；图层清单是独立的只读视图（「查看图层清单」按钮打开）。
    const ownedChip = event.target.closest("[data-owned-preview]");
    if (ownedChip) { run(() => tryOnOwnedItem(ownedChip.dataset.ownedPreview)); return; }
    const chip = event.target.closest("[data-tryon]");
    if (chip) { run(() => tryOnItem(chip.dataset.tryon)); return; }
    const slot = event.target.closest("[data-wardrobe-slot]");
    if (slot) { selectWardrobeSlot(slot.dataset.wardrobeSlot); return; }
    const mode = event.target.closest("[data-wardrobe-mode]");
    if (mode) { selectWardrobeMode(mode.dataset.wardrobeMode); return; }
    const action = event.target.closest("[data-wardrobe-act]");
    if (action) {
      const kind = action.dataset.wardrobeAct;
      // 加载失败时 appearance 是空的，此时「重试」要整段重拉外观，而不是只重画纸娃娃。
      run(() => (kind === "close-layer" ? closeWardrobeLayerPreview()
        : kind === "clear" ? clearWardrobeTryOn()
        : kind === "clear-slot" ? clearWardrobeSlot(wardrobeView.activeSlot)
          : kind === "layers" ? openWardrobeLayerPreview(wardrobeView.activeSlot, 0)
          : kind === "refresh" && !wardrobeView.appearance ? loadWardrobe(true)
            : refreshWardrobePortrait()));
      return;
    }
    const accountChip = event.target.closest("[data-wardrobe-account]");
    if (accountChip) { run(() => selectWardrobeAccount(accountChip.dataset.wardrobeAccount)); return; }
    const characterChip = event.target.closest("[data-wardrobe-character]");
    if (characterChip) { run(() => selectWardrobeCharacter(characterChip.dataset.wardrobeCharacter)); return; }
    if (event.target.closest("#wardrobeSave")) { run(submitWardrobe); return; }
    const registerAct = event.target.closest("[data-register-act]");
    if (registerAct) {
      const kind = registerAct.dataset.registerAct;
      run(() => (kind === "reset-all" ? resetRegisterBuckets({ all: true }) : loadRegisterPolicy(true)));
      return;
    }
    const resetIp = event.target.closest("[data-register-reset-ip]");
    if (resetIp) { run(() => resetRegisterBuckets({ ip: resetIp.dataset.registerResetIp })); return; }
    if (event.target.closest("#registerSave")) { run(submitRegisterPolicy); return; }
    if (event.target.closest("[data-refresh-local]")) run(refreshCurrent);
  });
  // 跨职业预览：换职业就清空试穿并按新 job 重拉候选与纸娃娃（只影响取材，不改角色存档）。
  document.addEventListener("change", event => {
    if (!event.target || event.target.id !== "wardrobeJob") return;
    const picked = event.target.value;
    wardrobeView = { ...wardrobeView, job: picked === "" ? null : Number(picked), tryOn: {}, mode: "slot" };
    const job = wardrobeJob();
    feedback(job === null ? "已恢复为角色自身职业的预览。" : `跨职业预览：job=${job}（只改纸娃娃取材与候选，玩家实际外观仍按自身职业）`);
    run(() => loadWardrobe(true));
  });
  document.addEventListener("keydown", event => {
    if (event.altKey && event.key.toLowerCase() === "r") {
      event.preventDefault();
      run(refreshCurrent);
    }
    // 抽屉打开时 Esc 关闭（手机端没有「点遮罩」的时候也能退出来）。
    if (event.key === "Escape" && navIsOpen()) setNavOpen(false);
  });
  document.documentElement.dataset.theme = localStorage.getItem("gm100.theme") || "light";
}

// 会话过期/缺失：记住当前页面再回登录页，登录成功后 login.js 会把我们送回来。
function handleUnauthorized(reason) {
  if (sessionRedirecting) return;
  sessionRedirecting = true;
  const hash = location.hash && location.hash !== "#" ? location.hash
    : (page && page !== "overview" ? "#" + page : "");
  const back = "/gm/" + hash;
  try { sessionStorage.setItem("gm.returnTo", back); } catch (ignored) { }
  feedback((reason || "会话已过期") + " · 正在回到登录页…", true);
  setSync("会话失效：正在回到登录页（登录后自动回到本页）");
  location.replace("/gm/login?next=" + encodeURIComponent(back));
}

function reconnectBanner(show, text) {
  let banner = document.getElementById("gmReconnect");
  if (!show) {
    if (banner) banner.remove();
    return;
  }
  if (!banner) {
    banner = document.createElement("div");
    banner.id = "gmReconnect";
    banner.className = "notice gm-reconnect";
    document.body.append(banner);
  }
  banner.textContent = text || "服务端正在重启/重连中，恢复后无需重新登录";
}

function scheduleReconnect(error) {
  if (reconnectTimer) return;
  if (reconnectAttempt >= reconnectDelays.length + 8) return;
  const delay = reconnectDelays[Math.min(reconnectAttempt, reconnectDelays.length - 1)];
  reconnectAttempt += 1;
  setConnection(false, error && error.message ? error.message : "连接中断");
  reconnectBanner(true, "服务端正在重启/重连中，恢复后无需重新登录（第 " + reconnectAttempt + " 次重试，" + Math.round(delay / 1000) + "s 后）");
  reconnectTimer = setTimeout(async () => {
    reconnectTimer = 0;
    try {
      await loadStatus();
      reconnectBanner(false);
      reconnectAttempt = 0;
      setConnection(true);
      feedback("");
      setSync("服务端已恢复 · " + clock());
    } catch (next) {
      if (next && next.status === 401) { handleUnauthorized(next.message); return; }
      scheduleReconnect(next);
    }
  }, delay);
}

// 会话自检：拿剩余时间显示在右下角身份徽标上（每分钟一次，别太频繁）。
async function refreshSession() {
  try {
    const info = await GmApi.session();
    sessionInfo = info;
    paintSessionBadge();
    reconnectBanner(false);
    return info;
  } catch (error) {
    if (error && error.status === 401) { handleUnauthorized("会话已过期"); return null; }
    scheduleReconnect(error);
    return null;
  }
}

function formatRemaining(seconds) {
  const total = Math.max(0, Number(seconds) || 0);
  if (total >= 3600) {
    const hours = Math.floor(total / 3600);
    const minutes = Math.round((total % 3600) / 60);
    return hours + " 小时" + (minutes ? " " + minutes + " 分" : "");
  }
  if (total >= 60) return Math.round(total / 60) + " 分钟";
  return total + " 秒";
}

function paintSessionBadge() {
  const badge = document.getElementById("s5a9-gm-scope");
  if (!badge) return;
  const base = "当前身份：" + (sessionInfo && sessionInfo.user ? "管理员 " + sessionInfo.user : "管理员");
  if (!sessionInfo || sessionInfo.source === "token") {
    badge.textContent = base + " · 令牌访问";
  } else if (sessionInfo.idleLeftSeconds > 0) {
    badge.textContent = base + " · 会话剩余 " + formatRemaining(sessionInfo.idleLeftSeconds);
  } else {
    badge.textContent = base + " · 会话已过期";
  }
  badge.title = "点击退出登录";
}

function bindSessionBadge() {
  const badge = document.getElementById("s5a9-gm-scope");
  if (!badge) return;
  badge.style.pointerEvents = "auto";
  badge.style.cursor = "pointer";
  badge.addEventListener("click", async () => {
    if (!window.confirm("退出登录？下次访问需要重新输入口令。")) return;
    try { await fetch("/gm/logout", { method: "POST", credentials: "same-origin", headers: { "X-GM-Request": "1" } }); } catch (ignored) { }
    sessionRedirecting = true;
    location.replace("/gm/login");
  });
  paintSessionBadge();
}

function startHeartbeat() {
  clearInterval(heartbeatTimer);
  // 每 5 分钟一次 /api/heartbeat：只刷新服务端 lastSeen，不再每 10 秒拉全量状态。
  heartbeatTimer = setInterval(async () => {
    try {
      await GmApi.heartbeat();
      setSync(`会话心跳正常 · ${clock()}`);
      await refreshSession();
    } catch (error) {
      if (error && error.status === 401) { handleUnauthorized("会话已过期"); return; }
      scheduleReconnect(error);
    }
  }, 300000);
  // 会话剩余时间单独刷（每分钟），与心跳解耦，界面上的倒计时才不会跳。
  clearInterval(sessionTimer);
  sessionTimer = setInterval(() => {
    if (!document.hidden) refreshSession();
  }, 60000);
  // 切回标签页/窗口聚焦时补一次心跳与剩余时间：
  document.addEventListener("visibilitychange", () => {
    if (!document.hidden) run(async () => { await refreshSession(); await GmApi.heartbeat(); });
  });
  window.addEventListener("focus", () => run(refreshSession));
}

function pageFromHash() {
  const value = (location.hash || "").replace(/^#/, "");
  return PAGES[value] ? value : "";
}

async function boot() {
  bindShell();
  const restored = pageFromHash();
  if (restored) page = restored;
  bindSessionBadge();
  try {
    await loadStatus();
    await loadAccounts();
    render();
    if (status) feedback("");
  } catch (error) {
    setConnection(false, error.message);
    setSync("连接失败：" + error.message);
    feedback(error.message, true);
    toast(error.message, true);
    render();
  }
  await refreshSession();
  startHeartbeat();
  if (restored) run(() => switchPage(restored));
}

document.addEventListener("DOMContentLoaded", boot, { once: true });
