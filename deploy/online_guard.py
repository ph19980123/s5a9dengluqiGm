#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""online_guard.py — s5a9 在线玩家探测（部署前检查，只读）

ONLINE n  +  每个在线玩家的 账号 / 角色 / 所在 Phase / 连接 / 对端 / 在线时长。

数据源二选一（默认 jsonl，零风险只读）：
  jsonl : SSH 读 /opt/s5a9/logs/server.jsonl，本进程代际内的 connected /
          authenticated / selected / Phase 事件配对，减掉 disconnected / closed。
  gm    : 管理员会话 POST/GET https://<YOUR_HOST>:23103/api/online
          （需要 GM 口令；连续失败会触发 15 分钟 429 锁定，默认不用）

用法：
    python online_guard.py                       # 打印在线情况，永远 exit 0
    python online_guard.py --require-empty       # 有人在线 -> exit 2
    python online_guard.py --source gm           # 走 GM 接口
    python online_guard.py --json                # 机器可读（部署脚本用）

退出码：0 = 空场/无需拦；2 = --require-empty 且有人在线；1 = 探测失败
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import hmac
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.request
import warnings

warnings.simplefilter("ignore")
for _s in (sys.stdout, sys.stderr):  # Windows 控制台按 UTF-8 输出，避免中文乱码
    try:
        _s.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import srv  # noqa: E402  (同目录 paramiko SSH 复用)

LOG = "/opt/s5a9/logs/server.jsonl"
READY = "/opt/s5a9/logs/ready.json"
GM_BASE = os.environ.get("GM_BASE", "").rstrip("/")
GM_USER = os.environ.get("GM_USER", "admin")
GM_PASSWORD = os.environ.get("GM_PASSWORD", "")

# 事件 -> 所在 Phase（后写覆盖前写）
PHASE_BY_KIND = {
    "selected": lambda d: d.get("UserState") or "CharacterSelect",
    "channel": lambda d: "ChannelSelect",
    "dungeon_entry": lambda d: "Dungeon",
    "formal_dungeon_entry": lambda d: "Dungeon",
    "formal_dungeon_move": lambda d: "Dungeon",
    "dungeon_selection_return": lambda d: "DungeonSelect",
    "formal_dungeon_return": lambda d: "Town",
    "formal_dungeon_settlement": lambda d: "Dungeon",
    "room_exit": lambda d: "Town",
    "town_travel_clear": lambda d: "Town",
    "town_area_enter_order": lambda d: "Town",
    "town_area_users": lambda d: "Town",
    "travel": lambda d: "Town",
    "position": lambda d: "Town",
    "exit": lambda d: "Offline",
}
# 这些事件的 Detail 直接带 Phase 字段（服务端权威阶段名）
PHASE_FIELD_KINDS = ("unimplemented", "quest_lifecycle", "formal_dungeon_death")

# 角色名只从这些事件里取（recv/send 的 Name 是包名，不能当角色名）
NAME_BY_KIND = {
    "formal_dungeon_entry": "CharacterName",
    "town_area_enter_order": "Name",
    "town_area_users": "Name",
    "social_initialize": "Name",
}


# ---------------------------------------------------------------- jsonl source
def _ssh(cmd: str) -> str:
    rc, out = srv.run(cmd, quiet=True)
    if rc != 0:
        raise RuntimeError("ssh cmd failed rc=%d: %s\n%s" % (rc, cmd, out[-500:]))
    return out


def _fetch_generation_lines() -> list[str]:
    """取本进程代际的日志行：从最后一个 listening 行开始。"""
    out = _ssh(
        "n=$(grep -n -F '\"server_ready\"' %s | tail -1 | cut -d: -f1); "
        "[ -z \"$n\" ] && n=1; n=$((n>40 ? n-40 : 1)); "
        "echo \"__START__$n\"; tail -n +$n %s" % (LOG, LOG)
    )
    if out.startswith("__START__"):
        first, _, rest = out.partition("\n")
        return rest.splitlines()
    return out.splitlines()


def collect_jsonl() -> dict:
    lines = _fetch_generation_lines()
    sessions: dict[int, dict] = {}
    pid = None
    for raw in lines:
        raw = raw.strip()
        if not raw:
            continue
        try:
            rec = json.loads(raw)
        except ValueError:
            continue
        kind = rec.get("Kind")
        d = rec.get("Detail") or {}
        if not isinstance(d, dict):
            continue
        ts = rec.get("Time") or ""
        if kind in ("server_ready", "ready"):
            pid = d.get("Pid") or pid
            continue
        conn = d.get("Connection")
        if conn is None:
            continue
        s = sessions.get(conn)
        if s is None:
            s = sessions[conn] = {
                "conn": conn, "protocol": None, "peer": None, "account": None,
                "char": None, "char_name": None, "phase": None,
                "since": None, "last": ts, "alive": True, "tick": 0,
            }
        s["tick"] += 1
        s["last"] = ts or s["last"]
        if kind == "connected":
            s["protocol"] = d.get("Protocol") or s["protocol"]
            s["peer"] = d.get("Peer") or s["peer"]
            s["since"] = ts
        elif kind == "authenticated":
            s["account"] = d.get("Account") or s["account"]
            s["since"] = s["since"] or ts
        elif kind in ("disconnected", "closed"):
            s["alive"] = False
            if kind == "disconnected":
                s["protocol"] = d.get("Protocol") or s["protocol"]
        else:
            if kind in PHASE_FIELD_KINDS and isinstance(d.get("Phase"), str):
                s["phase"] = d["Phase"]
            fn = PHASE_BY_KIND.get(kind)
            if fn:
                p = fn(d)
                if p:
                    s["phase"] = p
            if d.get("Character") is not None:
                s["char"] = d.get("Character")
            if d.get("CharacterId") is not None:
                s["char"] = d.get("CharacterId")
            nk = NAME_BY_KIND.get(kind)
            if nk:
                v = d.get(nk)
                if isinstance(v, str) and v:
                    s["char_name"] = v
    online = [
        s for s in sessions.values()
        if s["alive"] and s["account"]
    ]
    online.sort(key=lambda s: s["conn"])
    for s in online:
        s["age_s"] = _age(s.get("since") or s.get("last"))
    return {"source": "jsonl", "pid": pid, "online": online, "note": ""}


def _age(ts: str):
    if not ts:
        return None
    t = ts[:19]
    for fmt in ("%Y-%m-%dT%H:%M:%S",):
        try:
            return int(time.time() - time.mktime(time.strptime(t, fmt)) + _tz_offset(ts))
        except ValueError:
            continue
    return None


def _tz_offset(ts: str) -> int:
    # "2026-12-11T11:32:37.799+08:00" -> 服务端时间戳是 +08:00，本机同为 +08，无需补偿
    return 0


# ------------------------------------------------------------------- gm source
class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: D401
        return None


def _http(opener, method, path, body=None, headers=None):
    data = None
    hdrs = {"User-Agent": "s5a9-online-guard/1.0"}
    if body is not None:
        data = json.dumps(body).encode()
        hdrs["Content-Type"] = "application/json"
    if headers:
        hdrs.update(headers)
    req = urllib.request.Request(GM_BASE + path, data=data, headers=hdrs, method=method)
    try:
        with opener.open(req, timeout=20) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


def collect_gm() -> dict:
    ctx = ssl.create_default_context()
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    opener = urllib.request.build_opener(
        urllib.request.HTTPSHandler(context=ctx), _NoRedirect())
    st, _h, raw = _http(opener, "GET", "/gm/login")
    if st != 200:
        raise RuntimeError("GM challenge failed: HTTP %d" % st)
    ch = json.loads(raw.decode("utf-8"))
    key = hashlib.pbkdf2_hmac("sha256", GM_PASSWORD.encode("utf-8"),
                              base64.b64decode(ch["salt"]), int(ch["iterations"]), 32)
    proof = base64.b64encode(hmac.new(key, ch["nonce"].encode("utf-8"),
                                      hashlib.sha256).digest()).decode()
    st, hdrs, raw = _http(opener, "POST", "/gm/login",
                          {"user": GM_USER, "nonce": ch["nonce"], "proof": proof},
                          {"X-GM-Request": "1"})
    if st != 200:
        raise RuntimeError("GM login failed: HTTP %d %s" % (st, raw[:200]))
    cookie = (hdrs.get("Set-Cookie") or "").split(";")[0]
    st, _h, raw = _http(opener, "GET", "/api/online", headers={"Cookie": cookie})
    if st != 200:
        raise RuntimeError("GM /api/online failed: HTTP %d %s" % (st, raw[:200]))
    payload = json.loads(raw.decode("utf-8"))
    rows = payload
    for k in ("online", "players", "data", "items", "rows"):
        if isinstance(payload, dict) and isinstance(payload.get(k), list):
            rows = payload[k]
            break
    online = []
    if isinstance(rows, list):
        for i, r in enumerate(rows, 1):
            if not isinstance(r, dict):
                continue
            online.append({
                "conn": r.get("connection") or r.get("conn") or i,
                "account": str(r.get("account") or r.get("Account") or "?"),
                "char": r.get("character") or r.get("char") or r.get("Character"),
                "char_name": r.get("characterName") or r.get("name") or r.get("Name"),
                "phase": r.get("phase") or r.get("Phase") or r.get("stage"),
                "peer": r.get("peer") or r.get("Peer"),
                "since": r.get("since") or r.get("loginAt"),
                "age_s": r.get("onlineSeconds") or r.get("seconds"),
            })
    return {"source": "gm", "pid": None, "online": online,
            "note": "" if online else "gm 返回无在线记录"}


def collect(source: str = "jsonl") -> dict:
    if source == "jsonl":
        return collect_jsonl()
    if source == "gm":
        return collect_gm()
    try:
        return collect_jsonl()
    except Exception as exc:  # auto: jsonl 失败才落到 gm
        r = collect_gm()
        r["note"] = "jsonl 失败(%s)，已回退 gm" % exc
        return r


# ----------------------------------------------------------------------- main
def _fmt_age(sec):
    if sec is None:
        return "-"
    sec = int(sec)
    if sec < 60:
        return "%ds" % sec
    if sec < 3600:
        return "%dm%02ds" % (sec // 60, sec % 60)
    return "%dh%02dm" % (sec // 3600, (sec % 3600) // 60)


def main(argv=None):
    ap = argparse.ArgumentParser(description="s5a9 在线玩家探测（只读）")
    ap.add_argument("--source", choices=("jsonl", "gm", "auto"), default="jsonl")
    ap.add_argument("--require-empty", action="store_true",
                    help="有人在线时 exit 2（部署脚本前置判断）")
    ap.add_argument("--json", action="store_true", help="输出 JSON")
    args = ap.parse_args(argv)

    try:
        info = collect(args.source)
    except Exception as exc:
        print("ONLINE ? probe failed: %s" % exc)
        return 1

    online = info["online"]
    n = len(online)
    if args.json:
        print(json.dumps({"online": n, "pid": info.get("pid"),
                          "source": info.get("source"), "sessions": online},
                         ensure_ascii=False, default=str))
    else:
        print("ONLINE %d%s" % (n, "" if not info.get("pid") else "  pid=%s" % info["pid"]))
        if info.get("note"):
            print("  note: %s" % info["note"])
        for i, s in enumerate(online, 1):
            char = s.get("char") if s.get("char") is not None else "?"
            name = s.get("char_name") or ""
            print("  %d) account=%s char=%s%s phase=%s conn=%s peer=%s online=%s"
                  % (i, s.get("account"), char, ("(%s)" % name) if name else "",
                     s.get("phase") or "?", s.get("conn"), s.get("peer") or "-",
                     _fmt_age(s.get("age_s"))))
    if args.require_empty and n > 0:
        if not args.json:
            print("BLOCKED: %d 人在线，部署会把他们踢下线" % n)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
