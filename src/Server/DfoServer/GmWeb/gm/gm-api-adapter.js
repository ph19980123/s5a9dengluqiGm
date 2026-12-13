"use strict";
// S5A9 GM 工作台 → 本服接口适配层。
// 职责：① 19 行 100 接口 → 本服接口映射（读接口 + 物品搜索/图标/详情）；
//       ② 写操作按具体接口分派（第二批：发物品/等级经验/金币货币/公告/踢人），统一带 X-GM-Request: "1"
//          与 confirm:true；③ 把本服 {ok,data}/{ok,text}/裸 JSON 归一成 100 版页面期望的形状。
globalThis.GmApi = (() => {
  // 19 行映射表（对应 S9A4GmTool 的 19 个 100 版接口）。target 是本服实际地址；
  // enabled=false 的行只保留说明，调用会得到明确错误，页面按钮同步灰显。
  const ROUTES = Object.freeze([
    { id: "healthz", source: "/healthz", method: "GET", target: "/api/status", enabled: true, note: "进程/PVF/存档/在线数" },
    { id: "heartbeat", source: "/api/heartbeat", method: "GET", target: "/api/heartbeat", enabled: true, note: "会话心跳：刷新服务端 lastSeen（5 分钟一次）" },
    { id: "session", source: "/api/session", method: "GET", target: "/api/session", enabled: true, note: "会话自检：剩余空闲时间与到期时间" },
    { id: "accounts", source: "/api/accounts", method: "GET", target: "/api/accounts", enabled: true, note: "q 只按登录账号过滤" },
    { id: "characters", source: "/api/characters", method: "GET", target: "/api/accounts/{account}/characters", enabled: true, note: "account → 角色列表" },
    { id: "character", source: "/api/character", method: "GET", target: "identity + summary + wallet + stats", enabled: true, note: "character_id 先解析 account/name" },
    { id: "character-version", source: "/api/character-version", method: "GET", target: "/api/characters/{a}/{n}/identity", enabled: false, note: "首版不轮询版本" },
    { id: "edit", source: "/api/edit", method: "POST", target: "写操作按具体接口分派", enabled: false, note: "见 OPERATIONS：发物品/等级/金币/公告/踢人" },
    { id: "audit", source: "/api/audit", method: "GET", target: "/api/audit", enabled: true, note: "行数组 → {items}" },
    { id: "professions", source: "/api/professions", method: "GET", target: "/api/professions", enabled: false, note: "职业编辑未接通" },
    { id: "catalog", source: "/api/catalog", method: "GET", target: "/api/index-status", enabled: false, note: "首版不做分类导航" },
    { id: "items", source: "/api/items", method: "GET", target: "/api/items/search", enabled: true, note: "物品库走规范路径 /api/items/search；/api/items 是服务端为 100 版客户端保留的别名（limit 视作 pageSize）" },
    { id: "item", source: "/api/item", method: "GET", target: "/api/items/{id}", enabled: true, note: "物品详情/名称与图标校验" },
    { id: "item-options", source: "/api/item-options", method: "GET", target: "/api/item-options", enabled: true, note: "分类/职业/最大精炼/武器子类下拉（与 /api/items/categories 同源）" },
    { id: "quests", source: "/api/quests", method: "GET", target: "/api/characters/{a}/{n}/quest-search", enabled: true, note: "任务页列表：类型/状态/关键词分页" },
    { id: "quest-detail", source: "/api/quest-detail", method: "GET", target: "无", enabled: false, note: "任务页未接通" },
    { id: "quest-plan", source: "/api/quest-plan", method: "POST", target: "无", enabled: false, note: "任务页未接通" },
    { id: "quest-bulk-plan", source: "/api/quest-bulk-plan", method: "GET", target: "无", enabled: false, note: "任务页未接通" },
    { id: "event-resources", source: "/api/event-resources", method: "GET", target: "/api/events/resources", enabled: false, note: "活动页未接通" },
    { id: "event-resource", source: "/api/event-resource", method: "GET", target: "/api/events/resources", enabled: false, note: "活动页未接通" }
  ]);

  // 物品图标是第 20 条（任务要求的已点亮项）：/icon/{id} → /api/items/{id}/icon。
  const ICON_ROUTE = Object.freeze({ id: "icon", source: "/icon/{id}", method: "GET", target: "/api/items/{id}/icon", enabled: true, note: "PNG 图标" });

  // 写操作与只读视图不塞进 19 行 100 版映射表：直接列本服具体接口，页面按 id 调用。
  // 所有 POST 都由 write() 统一补 X-GM-Request: 1 与 confirm: true；服务端仍逐项复核参数与审计。
  const OPERATIONS = Object.freeze([
    { id: "grant-direct", method: "POST", target: "/api/direct/item", note: "发放物品：直接入包" },
    { id: "grant-mail", method: "POST", target: "/api/mail/item", note: "发放物品：邮件发送" },
    { id: "level", method: "POST", target: "/api/level", note: "改等级（保留技能）" },
    { id: "exp", method: "POST", target: "/api/exp", note: "累计经验 → 等级" },
    { id: "gold", method: "POST", target: "/api/gold", note: "角色金币" },
    { id: "currency", method: "POST", target: "/api/currency", note: "角色级货币 set/add/sub" },
    { id: "account-currency", method: "POST", target: "/api/account-currency", note: "账号共享货币" },
    { id: "notice", method: "POST", target: "/api/notice", note: "全服公告（本轮新增路由）" },
    { id: "kick", method: "POST", target: "/api/kick", note: "角色踢回选角" },
    { id: "disconnect", method: "POST", target: "/api/disconnect", note: "断开账号连接" },
    { id: "inventory", method: "GET", target: "/api/characters/{account}/{name}/inventory", note: "背包只读视图" },
    { id: "mails", method: "GET", target: "/api/characters/{account}/{name}/mails", note: "邮箱只读视图" },
    { id: "quest-search", method: "GET", target: "/api/characters/{account}/{name}/quest-search", note: "任务列表（只读，不写审计）" },
    { id: "quest-action", method: "POST", target: "/api/quests/action", note: "完成 / 重置指定任务（服务端复核目录与状态）" },
    { id: "quest-chain", method: "POST", target: "/api/quests/chain", note: "补齐任务整链" },
    { id: "quest-batch", method: "POST", target: "/api/quests/batch", note: "完成当前筛选（服务端复核编号子集）" },
    { id: "quest-clear", method: "POST", target: "/api/quests/clear", note: "清空任务完成记录" },
    { id: "career", method: "GET", target: "/api/characters/{account}/{name}/career", note: "职业/觉醒/SP/TP/技能聚合" },
    { id: "career-transfer", method: "POST", target: "/api/career/transfer", note: "转职/觉醒（组合校验）" },
    { id: "career-reset-skills", method: "POST", target: "/api/career/reset-skills", note: "重置技能点" },
    { id: "appearance", method: "GET", target: "/api/characters/{account}/{name}/management-appearance", note: "试衣间：时装栏/武器栏/存档版本" },
    { id: "appearance-save", method: "POST", target: "/api/characters/appearance", note: "试衣间：写入角色时装栏（confirm + 审计）" },
    { id: "portrait", method: "GET", target: "/api/characters/{account}/{name}/portrait", note: "纸娃娃预览 PNG（tryOn=…，缺 ImagePacks2 时返回中文错误）" },
    { id: "session", method: "GET", target: "/api/session", note: "会话自检：user/issuedAt/lastSeen/expiresAt/idleLeftSeconds（每分钟一次）" },
    { id: "heartbeat", method: "GET", target: "/api/heartbeat", note: "会话心跳：刷新 lastSeen，不拉全量状态" }
  ]);

  const writeError = (message, status, extra = {}) => Object.assign(new Error(message), { status: status || 0, definitive: true, ...extra });

  async function call(path, options = {}) {
    let response;
    try {
      response = await fetch(path, {
        cache: "no-store",
        credentials: "same-origin",
        ...options,
        headers: { Accept: "application/json", ...(options.headers || {}) }
      });
    } catch (cause) {
      throw Object.assign(new Error("无法连接本机 GM 服务，请确认服务端仍在运行。"), { status: 0, definitive: false, cause });
    }
    let payload;
    try {
      payload = await response.json();
    } catch {
      throw Object.assign(new Error("管理服务返回了不完整的响应（HTTP " + response.status + "）。"), {
        status: response.status, definitive: [400, 403, 404, 409].includes(response.status)
      });
    }
    if (!response.ok || (payload && payload.ok === false)) {
      throw Object.assign(new Error((payload && payload.error) || "操作失败（HTTP " + response.status + "）"), {
        status: response.status,
        definitive: [400, 403, 404, 409].includes(response.status) || response.status < 500
      });
    }
    // 统一拆信封：{ok,data} → data；{ok,text} → text；无信封（/api/status、/api/audit 行数组）原样返回。
    if (payload && typeof payload === "object" && !Array.isArray(payload) && Object.hasOwn(payload, "ok")) {
      if (Object.hasOwn(payload, "data")) return payload.data;
      if (Object.hasOwn(payload, "text")) return payload.text;
    }
    return payload;
  }

  const encode = value => encodeURIComponent(String(value ?? ""));

  // 所有写操作共用：同源 Cookie + X-GM-Request: 1 + confirm: true；错误文本原样抛给页面。
  async function write(path, body) {
    return call(path, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-GM-Request": "1" },
      body: JSON.stringify({ ...body, confirm: true })
    });
  }

  async function status() {
    const raw = await call("/api/status");
    return {
      id: "s5a9-gm",
      version: "s5a9",
      startedTicks: Date.parse(raw.startedAt || "") || 0,
      serverDirectory: raw.dataDirectory || "",
      clientDirectory: "",
      pid: raw.pid,
      channelPort: raw.channelPort,
      gamePort: raw.gamePort,
      gmPort: raw.gmPort,
      gmWebPort: raw.gmWebPort,
      online: raw.online,
      pvfPath: raw.pvfPath,
      startedAt: raw.startedAt
    };
  }

  // 会话自检：/api/session 直接返回扁平对象（不是 {ok,data} 信封），call() 会原样透传。
  async function session() {
    const raw = await call("/api/session");
    const pick = value => (value === undefined || value === null ? "" : String(value));
    return {
      user: pick(raw.user),
      issuedAt: pick(raw.issuedAt),
      lastSeen: pick(raw.lastSeen),
      expiresAt: pick(raw.expiresAt),
      idleLeftSeconds: Number(raw.idleLeftSeconds) || 0,
      idleMinutes: Number(raw.idleMinutes) || 0,
      ttlHours: Number(raw.ttlHours) || 0,
      source: pick(raw.source) || "session"
    };
  }

  // 心跳：只刷新服务端 lastSeen；401 由调用方决定回登录页。
  async function heartbeat() {
    const raw = await call("/api/heartbeat");
    return { ok: raw.ok !== false, user: String(raw.user || ""), at: String(raw.at || "") };
  }

  async function accounts(q = "") {
    const rows = await call("/api/accounts");
    if (!Array.isArray(rows)) throw writeError("账号列表返回了非数组。", 0);
    const keyword = String(q || "").trim().toLowerCase();
    const filtered = keyword ? rows.filter(row => String(row.account || "").toLowerCase().includes(keyword)) : rows;
    return {
      items: filtered.map(row => ({
        id: row.account,
        loginName: row.account,
        name: row.account,
        characters: row.characters,
        disabled: Boolean(row.disabled),
        revision: row.revision,
        status: row.disabled ? "已禁用" : (row.characters ? "正常" : "尚未创建角色")
      })),
      emptyMessage: keyword ? "没有匹配的登录账号（首版只按账号名过滤）。" : "服务端没有账号。"
    };
  }

  async function characters(account) {
    if (!account) return { items: [], emptyMessage: "请先选择账号。" };
    const rows = await call("/api/accounts/" + encode(account) + "/characters");
    return {
      items: (Array.isArray(rows) ? rows : []).map(row => ({
        id: row.id, name: row.name, level: row.level, slot: row.slot,
        job: row.job, growType: row.growType, gold: row.gold, revision: row.revision
      })),
      emptyMessage: "此账号尚未创建角色。"
    };
  }

  // character_id → account/name：本服以账号+角色名寻址，首版用账号名册反查；30s 内复用。
  let characterIndex = null;
  let characterIndexAt = 0;
  async function indexCharacters(force = false) {
    if (!force && characterIndex && Date.now() - characterIndexAt < 30000) return characterIndex;
    const roster = (await accounts("")).items;
    const lists = await Promise.all(roster.map(row =>
      call("/api/accounts/" + encode(row.id) + "/characters").catch(() => [])));
    const map = new Map();
    lists.forEach((rows, index) => (Array.isArray(rows) ? rows : []).forEach(row =>
      map.set(Number(row.id), { account: roster[index].id, name: row.name })));
    characterIndex = map;
    characterIndexAt = Date.now();
    return map;
  }

  function parseSummary(text) {
    const source = typeof text === "string" ? text : "";
    const number = key => {
      const match = source.match(new RegExp("(?:^| )" + key + "=(-?\\d+)"));
      return match ? Number(match[1]) : null;
    };
    const position = /(?:^| )pos=([^ ]+)/.exec(source);
    return {
      text: source,
      gold: number("gold"), sp: number("sp"), tp: number("tp"),
      quests: number("quests"), skills: number("skills"), story: number("story"),
      revision: number("rev"), slot: number("slot"),
      position: position ? position[1] : ""
    };
  }

  // 角色分区都走开发 GM 执行器；账号租约偶尔会被上一条命令短暂占住（409），读请求做有限重试。
  async function readSection(path) {
    let last;
    for (let attempt = 0; attempt < 3; attempt++) {
      try { return await call(path); }
      catch (error) {
        last = error;
        if (error.status !== 409 && error.status < 500) throw error;
        await new Promise(resolve => setTimeout(resolve, 250 * (attempt + 1)));
      }
    }
    throw last;
  }

  async function character(account, name) {
    const base = "/api/characters/" + encode(account) + "/" + encode(name);
    // 钱包/属性/摘要都走开发 GM 执行器，可能争用账号租约；逐段读取，避免并发拿租约偶发 409。
    const identity = await call(base + "/identity");
    const summary = await readSection(base + "/summary").catch(() => null);
    const wallet = await readSection(base + "/wallet").catch(() => null);
    const stats = await readSection(base + "/stats").catch(() => null);
    const parsed = parseSummary(summary);
    const currencies = wallet && Array.isArray(wallet.currencies) ? wallet.currencies : [];
    const amount = key => {
      const row = currencies.find(item => item.key === key);
      return row ? row.amount : 0;
    };
    const detail = {
      account, name,
      id: identity.id, slot: identity.slot, job: identity.job, growType: identity.growType,
      level: identity.level, revision: identity.revision,
      gold: wallet && Number.isFinite(wallet.gold) ? wallet.gold : (parsed.gold || 0),
      wallet, stats, summary: parsed.text, parsed,
      cera: amount("cera"), coin: amount("revive"),
      currencies: currencies.filter(row => Number(row.amount) !== 0),
      allCurrencies: currencies
    };
    // 100 版 /api/character 的兼容形状：页面首版只用 character_json 里的只读字段。
    const characterJson = {
      Id: detail.id, AccountId: account, Name: name, Level: detail.level, Job: detail.job,
      GrowType: detail.growType,
      Stats: {
        gold: detail.gold, coin: detail.coin, cera: detail.cera,
        fatigue: 0, fatigue_limit: 0, sp: parsed.sp ?? 0, tp: parsed.tp ?? 0, grow_type: detail.growType
      },
      Inventory: [], Equipment: [], GMInventory: [], GMMails: []
    };
    return {
      detail,
      character_json: JSON.stringify(characterJson),
      shared_json: "[]",
      revision: detail.revision,
      online: false,
      phase: "Unknown",
      cera: detail.cera
    };
  }

  async function characterById(id) {
    const role = Number(id);
    if (!Number.isSafeInteger(role) || role <= 0) throw writeError("角色 ID 无效。", 400);
    const hit = (await indexCharacters()).get(role);
    if (!hit) throw writeError("角色不存在，请刷新账号名册。", 404);
    return character(hit.account, hit.name);
  }

  async function audit(limit = 200) {
    const rows = await call("/api/audit?limit=" + encode(limit));
    const items = (Array.isArray(rows) ? rows : []).map(row => ({
      at: row.time || row.at || "",
      characterId: row.target || row.characterId || "",
      action: row.action || "",
      result: row.result || "",
      ok: Boolean(row.ok),
      operator: row.operator || "",
      command: row.command || ""
    }));
    return { items, total: items.length };
  }

  async function items(q = "", offset = 0, pageSize = 50) {
    const start = Number.isSafeInteger(offset) && offset > 0 ? offset : 0;
    const size = Math.min(Math.max(Number(pageSize) || 50, 1), 200);
    const query = new URLSearchParams({ q: String(q || ""), offset: String(start), pageSize: String(size) });
    const data = await call("/api/items/search?" + query.toString());
    const rows = Array.isArray(data.items) ? data.items : [];
    const total = Number(data.total) || rows.length;
    return {
      items: rows.map(row => ({
        id: row.id, name: row.name, level: row.minLevel ?? row.level ?? 0,
        rarity: row.rarity, kind: row.equipment ? "equipment" : "stackable",
        category: row.tag || "", categoryName: row.tag || "",
        subcategoryName: row.sub || "", set: row.set || 0,
        // 目录里的伪条目（id<=0，例如「金币」）服务端发不出去，页面据此禁用「选为发放物品」。
        sendable: row.sendable !== false && Number(row.id) > 0,
        grantable: false, description: "", path: "", iconPath: "", iconIndex: 0
      })),
      total,
      next: start + rows.length < total ? start + rows.length : -1
    };
  }

  const iconUrl = id => "/api/items/" + encode(id) + "/icon";

  async function item(id) {
    const value = Number(id);
    if (!Number.isSafeInteger(value) || value <= 0) throw writeError("物品 ID 无效。", 400);
    return call("/api/items/" + encode(value));
  }

  const basePath = (account, name) => "/api/characters/" + encode(account) + "/" + encode(name);

  async function inventory(account, name) {
    const data = await readSection(basePath(account, name) + "/inventory");
    return {
      name: data.name, id: data.id, revision: data.rev,
      gold: Number(data.gold) || 0, reviveCoins: Number(data.reviveCoins) || 0,
      winPoints: Number(data.winPoints) || 0, expansion: Number(data.expansion) || 0,
      cargoCapacity: Number(data.cargoCapacity) || 0,
      items: Array.isArray(data.items) ? data.items : []
    };
  }

  async function mails(account, name) {
    const data = await readSection(basePath(account, name) + "/mails");
    return { notLoaded: Number(data.notLoaded) || 0, mails: Array.isArray(data.mails) ? data.mails : [] };
  }

  // 任务页：只读列表走 quest-search（不写审计），写操作按服务端复核后的具体接口分派。
  async function questSearch(account, name, options = {}) {
    const query = new URLSearchParams({
      category: options.category || "*",
      status: options.status || "*",
      job: options.job === "any" ? "any" : "mine",
      page: String(options.page || 1),
      pageSize: String(Math.min(Math.max(Number(options.pageSize) || 50, 1), 500))
    });
    const keyword = String(options.q || "").trim();
    if (keyword) query.set("q", keyword);
    const data = await readSection(basePath(account, name) + "/quest-search?" + query.toString());
    return {
      total: Number(data.total) || 0, matched: Number(data.matched) || 0,
      page: Number(data.page) || 1, size: Number(data.size) || 50, pages: Number(data.pages) || 1,
      categories: Array.isArray(data.categories) ? data.categories : [],
      statusCounts: data.statusCounts || { todo: 0, active: 0, done: 0 },
      ids: Array.isArray(data.ids) ? data.ids.map(Number) : [],
      quests: (Array.isArray(data.quests) ? data.quests : []).map(row => ({
        id: Number(row.id), name: row.name || "", grade: row.grade || "", category: row.category || "other",
        minLevel: Number(row.minLevel) || 0, status: row.status || "todo",
        progress: row.progress || null,
        pre: Array.isArray(row.pre) ? row.pre : []
      }))
    };
  }

  const questAction = (account, name, quest, action) =>
    write("/api/quests/action", { account, name, quest: Number(quest), action: String(action) });
  const questChain = (account, name, quest) => write("/api/quests/chain", { account, name, quest: Number(quest) });
  const questBatch = (account, name, ids) => write("/api/quests/batch", { account, name, quests: (ids || []).map(Number) });
  const questClear = (account, name) => write("/api/quests/clear", { account, name });

  // 职业页：一次取职业/觉醒/SP/TP/技能与职业表选项；写操作复用 /api/career/*、/api/sp、/api/tp。
  async function career(account, name) {
    const data = await readSection(basePath(account, name) + "/career");
    return {
      account, name, id: Number(data.id), rev: Number(data.rev) || 0, level: Number(data.level) || 0,
      job: Number(data.job) || 0, growType: Number(data.growType) || 0, branch: Number(data.branch) || 0,
      awakening: Number(data.awakening) || 0,
      jobName: data.jobName || "", branchName: data.branchName || "", awakeningName: data.awakeningName || "",
      online: Boolean(data.online), initialized: data.initialized !== false,
      sp: data.sp == null ? null : Number(data.sp), tp: data.tp == null ? null : Number(data.tp),
      bonusSp: Number(data.bonusSp) || 0, bonusTp: Number(data.bonusTp) || 0,
      skills: (Array.isArray(data.skills) ? data.skills : []).map(skill =>
        ({ id: Number(skill.id), name: skill.name || "", level: Number(skill.level) || 0 })),
      options: Array.isArray(data.options) ? data.options : []
    };
  }
  const transfer = (account, name, job, branch, awakening) =>
    write("/api/career/transfer", { account, name, job: Number(job), branch: Number(branch), awakening: Number(awakening) });
  const resetSkills = (account, name) => write("/api/career/reset-skills", { account, name });
  const setSp = (account, name, value) => write("/api/sp", { account, name, value: Number(value) });
  const setTp = (account, name, value) => write("/api/tp", { account, name, value: Number(value) });

  // 发物品：mode=direct 直接入包（要求角色离线），mode=mail 邮件发送（在线也可）。
  // 增幅属性只接受 无增幅/力量/智力/体力/精神；增幅等级 0–31，选属性后须 1–31，服务端按物品类型复核上限。
  async function grantItem(mode, values) {
    if (mode !== "direct" && mode !== "mail") throw writeError("发放方式只能是直接入包或邮件发送。", 400);
    const body = {
      account: values.account, name: values.name,
      itemId: Number(values.itemId), count: Number(values.count),
      upgrade: Number(values.upgrade || 0), refine: Number(values.refine || 0)
    };
    const attribute = String(values.ampAttribute || "无增幅");
    if (attribute !== "无增幅") {
      body.ampAttribute = attribute;
      body.ampLevel = Number(values.ampLevel || 0);
    }
    return write(mode === "mail" ? "/api/mail/item" : "/api/direct/item", body);
  }

  const setLevel = (account, name, level) => write("/api/level", { account, name, level: Number(level) });
  const setExp = (account, name, exp) => write("/api/exp", { account, name, exp: Number(exp) });
  const setGold = (account, name, gold) => write("/api/gold", { account, name, gold: Number(gold) });
  const setCurrency = (account, name, key, op, amount) =>
    write("/api/currency", { account, name, key, op, amount: Number(amount) });
  const setAccountCurrency = (account, key, op, amount) =>
    write("/api/account-currency", { account, key, op, amount: Number(amount) });
  const notice = text => write("/api/notice", { text: String(text) });
  const disconnect = account => write("/api/disconnect", { account });
  const kick = (account, name) => write("/api/kick", { account, name });

  /* ───────────────────────── 试衣间 ───────────────────────── */
  // 一次读出角色外观栏与存档版本：ownedAvatars/ownedWeapons 是编号数组（ownedWeapons 可能是 {skinId} 对象行）。
  const idList = list => (Array.isArray(list) ? list : [])
    .map(row => Number(row && typeof row === "object" ? (row.skinId ?? row.SkinId ?? row.id ?? row.value) : row))
    .filter(id => Number.isSafeInteger(id) && id > 0);

  // equipment/wornAvatars 是「当前穿着」：0–12 号装备位 + 0–11 号装扮位，试衣间据此显示槽位默认值。
  const slotList = (list, max) => (Array.isArray(list) ? list : [])
    .map(row => ({
      slot: Number(row && row.slot),
      id: Number(row && row.id),
      kind: Number(row && row.kind) || 0,
      clear: Number(row && row.clear) || 0
    }))
    .filter(row => Number.isSafeInteger(row.slot) && row.slot >= 0 && row.slot <= max && row.id > 0);

  // 服务端从 2026-12-12p 起在 management-appearance 里多给 ownedAvatarItems：
  // [{id,name,tag,slot,rarity,equipped}]，名字/部位/稀有度由服务端解析（PVF 里只有 name_XXXX 占位符时 name 为空）。
  // 老 dll 没有这个字段时回落成空数组，前端按编号自建（界面显示「物品 #编号」）。
  function ownedAvatarItemList(value) {
    return (Array.isArray(value) ? value : [])
      .map(row => ({
        id: Number(row && row.id) || 0,
        name: typeof (row && row.name) === "string" ? row.name : "",
        tag: typeof (row && row.tag) === "string" ? row.tag : "",
        slot: Number(row && row.slot),
        rarity: Number(row && row.rarity) || 0,
        equipped: Boolean(row && row.equipped)
      }))
      .filter(row => row.id > 0);
  }

  async function appearance(account, name) {
    const data = await readSection(basePath(account, name) + "/management-appearance");
    return {
      account, name,
      characterId: Number(data.characterId) || 0, revision: Number(data.revision) || 0,
      job: Number(data.job) || 0, avatarCapacity: Number(data.avatarCapacity) || 0,
      ownedAvatars: idList(data.ownedAvatars), ownedWeapons: idList(data.ownedWeapons),
      ownedAvatarItems: ownedAvatarItemList(data.ownedAvatarItems),
      selectedWeapon: Number(data.selectedWeapon) || 0,
      changed: Boolean(data.changed), granted: Number(data.granted) || 0,
      skippedAvatars: Number(data.skippedAvatars) || 0,
      equipment: slotList(data.equipment, 12),
      wornAvatars: slotList(data.wornAvatars, 11)
    };
  }

  // tryOn 按出现顺序去重并截到 16 个（服务端正则 ^[0-9]{1,10}(,[0-9]{1,10}){0,15}$）。
  // scale 是像素放大倍数（服务端默认 2，允许 1–4）；stamp 只是防缓存查询串。
  // job 非空时只覆盖取材职业（跨职业预览），不改角色存档。
  function portraitUrl(account, name, tryOn, stamp, scale, job) {
    const ids = [...new Set(idList(tryOn))].slice(0, 16);
    const query = new URLSearchParams();
    if (ids.length) query.set("tryOn", ids.join(","));
    if (scale !== undefined && scale !== null) query.set("scale", String(scale));
    if (job !== undefined && job !== null && job !== "") query.set("job", String(job));
    if (stamp !== undefined && stamp !== null) query.set("v", String(stamp));
    const text = query.toString();
    return basePath(account, name) + "/portrait" + (text ? "?" + text : "");
  }

  // 纸娃娃预览：200 → blob URL；204 → 没有可画图层；400 → 抛出服务端 error 原文（中文）。
  async function portrait(account, name, tryOn, stamp, scale, job) {
    const url = portraitUrl(account, name, tryOn, stamp, scale, job);
    let response;
    try {
      response = await fetch(url, { cache: "no-store", credentials: "same-origin", headers: { Accept: "image/png" } });
    } catch (cause) {
      throw Object.assign(new Error("无法连接本机 GM 服务，请确认服务端仍在运行。"), { status: 0, definitive: false, cause });
    }
    if (response.status === 204)
      return { png: null, layers: response.headers.get("X-Avatar-Layers") || "", reason: "服务端没有画出任何图层（ImagePacks2 缺图或该外观不可显示）" };
    if (!response.ok) {
      let text = "预览失败（HTTP " + response.status + "）";
      try {
        const payload = await response.json();
        if (payload && typeof payload.error === "string" && payload.error) text = payload.error;
      } catch { /* 非 JSON 响应保留状态码文案 */ }
      throw Object.assign(new Error(text), { status: response.status, definitive: true });
    }
    return { png: URL.createObjectURL(await response.blob()), layers: response.headers.get("X-Avatar-Layers") || "", reason: "" };
  }

  // 图层清单：与 portrait 同一套查询参数，但返回 JSON（服务端 /portrait/layers）。
  // 脸部（界面槽位 2）与光环（界面槽位 9）不做试穿，只在这里看「这一件会画在哪一层、有没有解出像素」。
  function layerUrl(account, name, tryOn, stamp, scale, job) {
    return portraitUrl(account, name, tryOn, stamp, scale, job).replace(/\/portrait(\?|$)/, "/portrait/layers$1");
  }

  async function layers(account, name, tryOn, stamp, scale, job) {
    const url = layerUrl(account, name, tryOn, stamp, scale, job);
    let response;
    try {
      response = await fetch(url, { cache: "no-store", credentials: "same-origin", headers: { Accept: "application/json" } });
    } catch (cause) {
      throw Object.assign(new Error("无法连接本机 GM 服务，请确认服务端仍在运行。"), { status: 0, definitive: false, cause });
    }
    let payload = null;
    try { payload = await response.json(); } catch { /* 非 JSON 交给下面的状态码文案 */ }
    if (!response.ok) {
      const text = payload && typeof payload.error === "string" && payload.error ? payload.error : "图层清单读取失败（HTTP " + response.status + "）";
      throw Object.assign(new Error(text), { status: response.status, definitive: true });
    }
    return payload && payload.data ? payload.data : { layers: [], notes: [] };
  }

  // 物品检索的通用入口（试衣间按 tag=g:avatar + 职业拉候选，服务端 pageSize 上限 200）。
  async function itemQuery(params) {
    const query = new URLSearchParams();
    for (const [key, value] of Object.entries(params || {})) {
      if (value === undefined || value === null || value === "") continue;
      query.set(key, String(value));
    }
    return call("/api/items/search?" + query.toString());
  }

  // 保存外观 = 把选中的装扮写入角色时装栏（未拥有的由服务端解锁发放），必须带角色 id 与存档版本。
  function saveAppearance(values) {
    const avatarIds = [...new Set(idList(values.avatarIds))];
    if (!avatarIds.length) throw writeError("没有可写入的时装：请先试穿至少一件时装。", 400);
    return write("/api/characters/appearance", {
      account: values.account, name: values.name,
      characterId: Number(values.characterId), revision: Number(values.revision),
      mode: "avatar", weaponIds: [], avatarIds
    });
  }

  // ───────────── 注册策略（/api/register-policy*）：配置读写 + 桶占用 + 解封 ─────────────
  // 读：当前策略 + 生效值 + 来源（file/flags）+ 今日放行/拒绝统计。
  function registerPolicy() {
    return call("/api/register-policy");
  }

  // 写：整体覆盖（缺字段由服务端按当前值补齐）；confirm 由 write() 统一附加。
  // bucket 默认 ip+device（与改造前的计数键逐字节一致），切换其它值只影响后续计数桶。
  function saveRegisterPolicy(values) {
    const list = rows => (Array.isArray(rows) ? rows : String(rows || "").split(/[\s,]+/))
      .map(text => String(text || "").trim()).filter(Boolean);
    return write("/api/register-policy", {
      enabled: Boolean(values.enabled),
      windowHours: Number(values.windowHours),
      maxAccounts: Number(values.maxAccounts),
      bucket: String(values.bucket || "ip+device"),
      requireDevice: Boolean(values.requireDevice),
      applyTo: String(values.applyTo || "both"),
      whitelist: list(values.whitelist),
      blacklist: list(values.blacklist)
    });
  }

  // 桶占用：token / compat 两个口一起返回，按 used 倒序。
  function registerBuckets(limit) {
    return call("/api/register-policy/buckets" + (limit ? "?limit=" + encodeURIComponent(String(limit)) : ""));
  }

  // 解封：{ip} 清该 IP 的全部桶（含 device 细分），{all:true} 全清。
  function resetRegisterPolicy(values) {
    const body = values && values.all ? { all: true } : { ip: String((values && values.ip) || "") };
    return write("/api/register-policy/reset", body);
  }

  // 100 版 api() 路由入口：命中 19 行映射表后按 id 分派；未接通的行给出可读错误。
  async function request(source, options = {}) {
    const url = new URL(String(source), location.href);
    const method = String(options.method || (options.body ? "POST" : "GET")).toUpperCase();
    let route = ROUTES.find(row => row.source === url.pathname && row.method === method);
    if (!route && url.pathname === "/icon") route = ICON_ROUTE;
    if (!route) throw writeError("100 版接口未纳入映射表：" + method + " " + url.pathname, 0);
    if (!route.enabled) throw writeError("首版未接通：" + route.source + "（" + route.note + "）", 0, { disabled: true });
    switch (route.id) {
      case "healthz":
      case "heartbeat":
        return status();
      case "accounts":
        return accounts(url.searchParams.get("q") || "");
      case "characters":
        return characters(url.searchParams.get("account") || "");
      case "character":
        return characterById(url.searchParams.get("character_id"));
      case "audit":
        return audit();
      case "items": {
        const cursor = Number(url.searchParams.get("cursor") || 0);
        return items(url.searchParams.get("q") || "", Number.isSafeInteger(cursor) && cursor > 0 ? cursor : 0);
      }
      case "item":
        return item(url.searchParams.get("id"));
      default:
        throw writeError("映射表缺少分派：" + route.id, 0);
    }
  }

  return Object.freeze({
    ROUTES, ICON_ROUTE, OPERATIONS, request, status, session, heartbeat, accounts, characters, character, characterById,
    audit, items, item, inventory, mails, iconUrl, grantItem, setLevel, setExp, setGold, setCurrency,
    setAccountCurrency, notice, disconnect, kick,
    questSearch, questAction, questChain, questBatch, questClear,
    career, transfer, resetSkills, setSp, setTp,
    appearance, portrait, portraitUrl, layers, layerUrl, itemQuery, saveAppearance,
    registerPolicy, saveRegisterPolicy, registerBuckets, resetRegisterPolicy,
    invalidateCharacters: () => indexCharacters(true)
  });
})();
