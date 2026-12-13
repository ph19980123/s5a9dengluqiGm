"use strict";
// The exact body, including its revision and request ID, survives uncertain HTTP outcomes.
// A new request is allowed only after success, an explicit rejection, or manual abandonment.
globalThis.GmRequests = (() => {
  const defaultMail = () => ({ title: "GM 物资补给", body: "祝您冒险愉快！", gold: 0 });
  function mailValues(cart, draft) {
    const gold = Number(draft.gold);
    if (!Number.isSafeInteger(gold) || gold < 0 || gold > 4294967295) throw Error("邮件金币必须是 0..4294967295 的整数。");
    const items = [];
    for (const row of cart) {
      const count = Number(row.count), limit = row.kind === "equipment" ? 1 : Math.min(Number(row.stackLimit), 4294967295);
      if (!row.grantable || !Number.isSafeInteger(row.id) || row.id <= 0 || row.id > 2147483647) throw Error("清单中有当前不能发放的物品。");
      if (!Number.isSafeInteger(count) || count <= 0 || !Number.isSafeInteger(limit) || limit <= 0) throw Error("物品数量必须是正整数。");
      const slots = Math.ceil(count / limit);
      if (slots + items.length > 100) throw Error("清单拆分后超过 100 个邮件附件，请减少数量或分次发送。");
      for (let left = count; left > 0; left -= limit) items.push({ id: row.id, count: Math.min(left, limit),
        ...(row.attributes ? {attributes: JSON.parse(JSON.stringify(row.attributes))} : {}) });
    }
    if (!items.length && !gold) throw Error("请先加入物品或填写邮件金币。");
    return { title: String(draft.title || defaultMail().title), body: String(draft.body ?? ""), gold, items };
  }
  class MailDrafts {
    constructor(storage, key) { this.storage = storage; this.key = key; }
    load(character) {
      const saved = this.storage.getItem(this.key + ":" + character.Id);
      if (!saved) return { cart: [], mail: defaultMail() };
      try {
        const value = JSON.parse(saved);
        if (value.account !== character.AccountId || !Array.isArray(value.cart) || value.cart.length > 100) throw Error("draft mismatch");
        return { cart: value.cart, mail: { ...defaultMail(), ...value.mail } };
      } catch { return { cart: [], mail: defaultMail() }; }
    }
    save(character, cart, mail) {
      this.storage.setItem(this.key + ":" + character.Id, JSON.stringify({ account: character.AccountId, cart, mail }));
    }
    clear(id) { this.storage.removeItem(this.key + ":" + id); }
  }
  function equipmentChanges(item, values) {
    const patch = { list: item.list, slot: item.slot, itemId: item.itemId };
    const bounds = {
      upgrade: [0, 31], remodel: [0, 30], forge: [0, 8], amplifyType: [0, 4], amplifyValue: [0, 65535],
      qualityGrade: [0, 4], qualitySeed: [1, 999999998], durability: [0, Math.min(item.maxDurability, 65535)]
    };
    let changed = false;
    for (const [field, raw] of Object.entries(values)) {
      if(field === "autoAttributes"){if(raw!==true)throw Error("自动属性配置无效");continue;}
      if(field === "randomizeOdd" && raw === true){patch.randomizeOdd=true;changed=true;continue;}
      if(field === "oddOptions"){
        if(JSON.stringify(raw)!==JSON.stringify(item.oddOptions)){patch.oddOptions=JSON.parse(JSON.stringify(raw));changed=true;}continue;
      }
      if (!Object.hasOwn(bounds, field)) throw Error("不支持的装备字段：" + field);
      const value = typeof raw === "string" && raw.trim() === "" ? NaN : Number(raw);
      // Unchanged native values (including unknown flags/seeds) are never normalized or sent.
      if (value === item[field]) continue;
      if (!Number.isSafeInteger(value) || value < bounds[field][0] || value > bounds[field][1])
        throw Error(field + " 超出可编辑范围；未修改的现有值会完整保留。");
      if (field === "forge" && !item.weapon) throw Error("只有武器可以修改锻造等级。");
      if ((field === "amplifyType" || field === "amplifyValue") && item.amplifyType > 4)
        throw Error("此装备的增幅标志只读，不能覆盖。");
      patch[field] = value; changed = true;
    }
    if (!changed) throw Error("没有修改装备属性。");
    if (!values.autoAttributes && (Object.hasOwn(patch, "amplifyType") || Object.hasOwn(patch, "amplifyValue")) &&
        (patch.amplifyType ?? item.amplifyType) === 0 && (patch.amplifyValue ?? item.amplifyValue) !== 0)
      throw Error("未选择增幅方向时，增幅数值必须为0。");
    if(values.autoAttributes===true)patch.autoAttributes=true;
    return patch;
  }
  class PendingEdits {
    constructor(storage, key) {
      this.storage = storage;
      this.key = key;
      this.pending = null;
      const saved = storage.getItem(key);
      if (!saved) return;
      try {
        const pending = JSON.parse(saved), request = JSON.parse(pending.body);
        if (!Number.isSafeInteger(request.character_id) || request.character_id <= 0 ||
            !Number.isSafeInteger(request.expectedRevision) || request.expectedRevision < 0 ||
            !/^[0-9a-f-]{36}$/i.test(request.requestId) || typeof request.action !== "string" ||
            !pending.account || !pending.name) throw Error("Invalid saved GM request");
        this.pending = Object.freeze(pending);
      } catch {
        throw Error("待确认请求记录损坏，请关闭此 GM 标签页后重新打开；发送前先核对角色邮箱与操作记录。");
      }
    }
    prepare(snapshot, action, values, requestId) {
      if (this.pending) throw Error("请先处理上一次结果未确认的请求。");
      const c = snapshot.character;
      const pending = Object.freeze({
        account: String(c.AccountId), name: String(c.Name),
        body: JSON.stringify({ character_id: c.Id, expectedRevision: snapshot.revision, requestId, action, values })
      });
      // Persist before transport. Storage errors must not start a non-retryable asset write.
      this.storage.setItem(this.key, JSON.stringify(pending));
      this.pending = pending;
      return pending;
    }
    abandon() {
      this.storage.removeItem(this.key);
      this.pending = null;
    }
    async submit(send) {
      const pending = this.pending;
      if (!pending) throw Error("没有待重试请求。");
      let response;
      try { response = await send(pending.body); }
      catch (error) {
        if (error.definitive) this.abandon();
        throw error;
      }
      this.abandon();
      return { response, request: JSON.parse(pending.body), recipient: pending };
    }
  }
  return Object.freeze({ PendingEdits, equipmentChanges, mailValues, MailDrafts, defaultMail });
})();
