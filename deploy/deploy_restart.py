#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""S5A9 公告式重启（唯一允许的重启入口，禁止裸 systemctl restart）。

流程：预检 -> 全服公告（GM /api/notice）-> 等 N 秒 -> systemctl stop（SIGTERM 优雅停机）
      -> 有 DfoServer.dll.new 就替换（旧 dll 自动备份）-> systemctl start
      -> 以 server.jsonl 里**新的** server_ready 为就绪判据 -> 端口与 /api/status 复核。

注意：**不要**用 root 写 logs/stop.request 来停机。那会留下 root 拥有的文件，
ExecStop 以 s5a9 身份截断失败 → status=2/INVALIDARGUMENT → Restart=on-failure
抢先拉起 → NRestarts 变 1（2026-12-11 13:48 事故）。改用 SIGTERM（约 3 秒干净退出）。

用法：
    python deploy_restart.py --dry-run
    python deploy_restart.py --announce "GM 工作台会话修复，重启期间网页会自动重连" --announce-wait 45 --yes
    python deploy_restart.py --require-empty            # 有玩家在线就不重启（退出码 3）

退出码：0 成功 / 1 预检失败 / 2 重启后未就绪 / 3 有玩家在线且要求空场
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import hmac
import http.client
import json
import os
import re
import socket
import ssl
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import srv  # noqa: E402  (本目录 paramiko 封装：run(cmd) -> (rc, text), put(), get())

HOST = os.environ.get("S5A9_HOST", "")
GM_PORT = int(os.environ.get("S5A9_GM_PORT", "23103"))
CA_FILE = os.environ.get("S5A9_CA_FILE", os.path.join(HERE, "s5a9-ca.crt"))
ADMIN_USER = os.environ.get("S5A9_GM_ADMIN_USER", "admin")
ADMIN_PASSWORD = os.environ.get("S5A9_GM_ADMIN_PASSWORD", "")
READY_TIMEOUT = 240
DEFAULT_ANNOUNCE = "服务器即将重启更新（约 40 秒），会自动断开，稍后重新登录即可"


def port_open(port: int, timeout: float = 3.0) -> bool:
    try:
        with socket.create_connection((HOST, port), timeout=timeout):
            return True
    except OSError:
        return False


def _conn():
    if not os.path.exists(CA_FILE):
        raise RuntimeError(f"缺少 CA 文件：{CA_FILE}")
    ctx = ssl.create_default_context(cafile=CA_FILE)
    return http.client.HTTPSConnection(HOST, GM_PORT, context=ctx, timeout=30)


def gm_login() -> str:
    c = _conn()
    c.request("GET", "/gm/login", None, {"Host": f"{HOST}:{GM_PORT}"})
    r = c.getresponse()
    challenge = json.loads(r.read())
    c.close()

    verifier = hashlib.pbkdf2_hmac(
        "sha256",
        ADMIN_PASSWORD.encode(),
        base64.b64decode(challenge["salt"]),
        int(challenge["iterations"]),
        32,
    )
    proof = base64.b64encode(
        hmac.new(verifier, challenge["nonce"].encode(), hashlib.sha256).digest()
    ).decode()
    body = json.dumps({"user": ADMIN_USER, "nonce": challenge["nonce"], "proof": proof})

    c = _conn()
    c.request(
        "POST",
        "/gm/login",
        body,
        {"Host": f"{HOST}:{GM_PORT}", "Content-Type": "application/json", "X-GM-Request": "1"},
    )
    r = c.getresponse()
    payload = r.read()
    headers = r.getheaders()
    c.close()
    if r.status != 200:
        raise RuntimeError(f"GM 登录失败 {r.status}: {payload[:200]!r}")
    for name, value in headers:
        if name.lower() == "set-cookie" and value.startswith("gm_session="):
            return value.split(";", 1)[0].split("=", 1)[1]
    raise RuntimeError("GM 登录成功但没有 gm_session")


def gm_call(token: str, method: str, path: str, body: dict | None = None):
    c = _conn()
    headers = {"Host": f"{HOST}:{GM_PORT}", "Cookie": f"gm_session={token}"}
    payload = None
    if body is not None:
        payload = json.dumps(body)
        headers["Content-Type"] = "application/json"
        headers["X-GM-Request"] = "1"
    c.request(method, path, payload, headers)
    r = c.getresponse()
    data = r.read()
    c.close()
    return r.status, data


def status() -> dict:
    code, data = gm_call(gm_login(), "GET", "/api/status")
    if code != 200:
        raise RuntimeError(f"/api/status {code}: {data[:200]!r}")
    payload = json.loads(data)
    return payload.get("data", payload)


def announce(text: str) -> None:
    code, data = gm_call(gm_login(), "POST", "/api/notice", {"text": text, "confirm": True})
    if code != 200:
        raise RuntimeError(f"公告失败 {code}: {data[:300]!r}")


def ssh(cmd: str, quiet: bool = True) -> tuple[int, str]:
    return srv.run(cmd, quiet=quiet)


def ready_count() -> int:
    rc, out = ssh("grep -c 'server_ready' /opt/s5a9/logs/server.jsonl 2>/dev/null || true")
    return int(re.sub(r"\D", "", out) or 0)


def main() -> int:
    ap = argparse.ArgumentParser(description="S5A9 公告式重启")
    ap.add_argument("--announce", default=DEFAULT_ANNOUNCE)
    ap.add_argument("--announce-wait", type=int, default=45)
    ap.add_argument("--no-announce", action="store_true", help="不公告（空场维护用）")
    ap.add_argument("--require-empty", action="store_true")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--yes", action="store_true")
    args = ap.parse_args()

    if len(args.announce.encode("utf-8")) > 600:
        print("公告超过 600 字节（服务端限制）", file=sys.stderr)
        return 1

    # ---------- 预检 ----------
    for port in (GM_PORT, 15100, 15101):
        if not port_open(port):
            print(f"[pre] 端口 {port} 不通", file=sys.stderr)
            return 1
    info = status()
    online = int(info.get("online") or 0)
    print(f"[pre] online={online} pid={info.get('pid')} channel={info.get('channelPort')} game={info.get('gamePort')}")

    # 待替换产物：接受任意 DfoServer.dll.new*（.new / .new2 / .new3…），取 mtime 最新的那个。
    # 2026-12-12 事故：代理把新 dll 放成 .new2，而这里只认 .new → 什么都没换，白重启一次。
    rc, out = ssh("ls -1t /opt/s5a9/app/DfoServer.dll.new* 2>/dev/null || true")
    pending_name = ""
    for line in out.split():
        name = line.strip()
        if name.startswith("/opt/s5a9/app/DfoServer.dll.new"):
            pending_name = name.rsplit("/", 1)[-1]
            break
    pending = bool(pending_name)
    if pending:
        print(f"[pre] 发现待替换的 {pending_name}")

    # 待替换的 schema：Sqlite/game_schema.sql 磁盘文件优先于嵌入资源（SqliteDatabaseBootstrap.cs:80），
    # 建新库时若还是旧 schema，会出现「user_version=226 但缺 account_stats_* 表」→ 首次写统计即 no such table。
    # 所以 .new 存在就必须跟着 dll 一起换（旧文件备份）。
    rc, out = ssh("ls -1 /opt/s5a9/app/Sqlite/game_schema.sql.new 2>/dev/null || true")
    schema_pending = "game_schema.sql.new" in out
    if schema_pending:
        print("[pre] 发现待替换的 Sqlite/game_schema.sql.new")
    rc, out = ssh("systemctl is-active s5a9 || true")
    print(f"[pre] is-active={out.strip()}")

    if online and args.require_empty:
        print(f"[pre] 有 {online} 人在线，--require-empty 下不重启", file=sys.stderr)
        return 3
    if online:
        print(f"[pre] 注意：在线 {online} 人，公告后等 {args.announce_wait}s 再停")
    if args.dry_run:
        print("[pre] dry-run：不执行任何改动")
        return 0
    if not args.yes and sys.stdin.isatty():
        if input("确认执行公告式重启？输入 yes 继续：").strip().lower() != "yes":
            print("已取消")
            return 0

    # ---------- 公告 ----------
    if not args.no_announce:
        try:
            announce(args.announce)
            print(f"[announce] 已发全服公告：{args.announce}")
        except Exception as exc:
            print(f"[warn] 公告失败，继续（无公告重启）：{exc}")
        if args.announce_wait > 0:
            print(f"[announce] 等待 {args.announce_wait}s…")
            time.sleep(args.announce_wait)

    # ---------- 优雅停机 ----------
    # 用 systemctl stop（SIGTERM）而不是 root 写 stop.request：
    # 以 root 写会留下 root 拥有的 stop.request，ExecStop 以 s5a9 身份截断失败
    # （status=2/INVALIDARGUMENT）→ Restart=on-failure 抢先拉起 → NRestarts 变 1。
    # 顺手清掉历史遗留的 root 文件，避免 ExecStop 再次失败。
    print("[stop] systemctl stop s5a9（SIGTERM 优雅停机）")
    ssh("rm -f /opt/s5a9/logs/stop.request 2>/dev/null; systemctl stop s5a9; echo ok")
    deadline = time.time() + 90
    while time.time() < deadline:
        rc, out = ssh("systemctl is-active s5a9 || true")
        if out.strip() != "active":
            print(f"[stop] 已停止（is-active={out.strip()}）")
            break
        time.sleep(2)
    else:
        print("[fail] 90s 内没停下来", file=sys.stderr)
        return 2

    # ---------- 替换 dll ----------
    if pending:
        rc, out = ssh(
            "cd /opt/s5a9/app && ts=$(date +%Y%m%d-%H%M%S) && "
            "cp -p DfoServer.dll DfoServer.dll.bak-$ts && "
            f"mv -f {pending_name} DfoServer.dll && "
            "chown s5a9:s5a9 DfoServer.dll && chmod 644 DfoServer.dll && "
            "echo swapped:$ts && sha256sum DfoServer.dll"
        )
        print("[swap]", out.strip())

    # ---------- 替换 schema（必须与 dll 同批，否则新库会缺表） ----------
    if schema_pending:
        rc, out = ssh(
            "cd /opt/s5a9/app/Sqlite && ts=$(date +%Y%m%d-%H%M%S) && "
            "cp -p game_schema.sql game_schema.sql.bak-$ts && "
            "mv -f game_schema.sql.new game_schema.sql && "
            "chown s5a9:s5a9 game_schema.sql && chmod 664 game_schema.sql && "
            "echo schema-swapped:$ts && sha256sum game_schema.sql"
        )
        print("[swap-schema]", out.strip())

    # ---------- 启动 + 等就绪 ----------
    baseline = ready_count()
    print(f"[start] systemctl start s5a9（基线 server_ready={baseline}）")
    ssh("systemctl start s5a9")

    deadline = time.time() + READY_TIMEOUT
    while time.time() < deadline:
        rc, out = ssh("systemctl is-active s5a9 || true")
        active = out.strip()
        if active == "active" and ready_count() > baseline:
            print("[ready] server_ready 已出现")
            break
        time.sleep(3)
    else:
        print(f"[fail] {READY_TIMEOUT}s 内没等到 server_ready", file=sys.stderr)
        return 2

    # ---------- 复核 ----------
    ok = True
    for port in (15100, 15101, 15106, GM_PORT):
        state = port_open(port)
        ok = ok and state
        print(f"[check] {port} {'OK' if state else 'FAIL'}")
    info = status()
    print(f"[ok] online={info.get('online')} pid={info.get('pid')} saveVersion={info.get('saveVersion')}")

    # 库版本与统计三表（只读，确认这次换库/迁移的结果）
    rc, out = ssh(
        "python3 - <<'EOF'\n"
        "import sqlite3\n"
        "c=sqlite3.connect('file:/opt/s5a9/data/game.db?mode=ro',uri=True)\n"
        "print('user_version', c.execute('pragma user_version').fetchone()[0])\n"
        "n=[r[0] for r in c.execute(\"select name from sqlite_master where type='table'\")]\n"
        "print('tables', len(n))\n"
        "for t in ('account_stats_daily','account_stats_receipts','character_daily_activity'):\n"
        "    print(t, 'OK' if t in n else 'MISSING')\n"
        "EOF"
    )
    print("[check-db]", out.strip().replace("\n", " | "))
    return 0 if ok else 2


if __name__ == "__main__":
    sys.exit(main())
