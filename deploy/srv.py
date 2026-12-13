#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Tiny SSH helper for the s5a9 deployment (paramiko)."""
import os
import sys
import time

import paramiko

HOST = os.environ.get("S5A9_HOST", "")
PORT = int(os.environ.get("S5A9_PORT", "22"))
USER = os.environ.get("S5A9_USER", "root")


def _read_pass():
    """口令只从环境变量读（S5A9_PASS）；仓库里不放任何凭据文件。"""
    p = os.environ.get("S5A9_PASS")
    if p:
        return p
    raise SystemExit("S5A9_PASS 未设置")


PASS = _read_pass()

_client = None


def client():
    global _client
    if _client is None:
        c = paramiko.SSHClient()
        c.set_missing_host_key_policy(paramiko.AutoAddPolicy())
        c.connect(HOST, port=PORT, username=USER, password=PASS,
                  timeout=25, banner_timeout=25, auth_timeout=25,
                  allow_agent=False, look_for_keys=False)
        tr = c.get_transport()
        tr.set_keepalive(30)
        _client = c
    return _client


def run(cmd, timeout=1800, quiet=False):
    """Run a command, stream output, return (rc, stdout+stderr)."""
    c = client()
    chan = c.get_transport().open_session()
    chan.settimeout(timeout)
    chan.exec_command(cmd)
    out = []
    while True:
        if chan.recv_ready():
            data = chan.recv(65536).decode("utf-8", "replace")
            out.append(data)
            if not quiet:
                sys.stdout.write(data)
                sys.stdout.flush()
        if chan.recv_stderr_ready():
            data = chan.recv_stderr(65536).decode("utf-8", "replace")
            out.append(data)
            if not quiet:
                sys.stderr.write(data)
                sys.stderr.flush()
        if chan.exit_status_ready() and not chan.recv_ready() and not chan.recv_stderr_ready():
            break
        time.sleep(0.02)
    rc = chan.recv_exit_status()
    chan.close()
    return rc, "".join(out)


def put(local, remote):
    sftp = client().open_sftp()
    try:
        d = os.path.dirname(remote)
        if d:
            try:
                sftp.stat(d)
            except IOError:
                run("mkdir -p '%s'" % d, quiet=True)
        sftp.put(local, remote)
        return sftp.stat(remote).st_size
    finally:
        sftp.close()


def get(remote, local):
    sftp = client().open_sftp()
    try:
        sftp.get(remote, local)
        return os.path.getsize(local)
    finally:
        sftp.close()


if __name__ == "__main__":
    if len(sys.argv) < 2:
        print("usage: srv.py '<command>'")
        sys.exit(2)
    rc, out = run(sys.argv[1])
    print("\n[exit %d]" % rc)
    sys.exit(rc)
