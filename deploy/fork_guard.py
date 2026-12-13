"""生成「我方改动保护清单」fork-manifest.json，并提供覆盖守卫。

三个输入（路径可用环境变量覆盖，默认按仓库布局推导）：
  基准 upstream 候选树（用户下载的上游包）        S5A9_FORK_UPSTREAM
  我方最新树                                       S5A9_FORK_OURS
  基线快照                                         S5A9_FORK_BASE

对 Server/DfoServer 下每个文件分类：
  same        三方一致
  added       我方新增（上游没有）
  forked      我方改过（上游与基线一致 ⇒ 上游没改，覆盖=丢掉我们的改动）
  upstream    上游真的改了且我们没动（可安全取用）
  conflict    双方都改（需人工合）

用法：
  python fork_guard.py --build           生成/刷新 fork-manifest.json
  python fork_guard.py --check <候选树>   检查某份上游包/合并候选会不会覆盖我们的改动
"""
import argparse, hashlib, json, os, sys

_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.dirname(_HERE)
OURS = os.environ.get('S5A9_FORK_OURS', os.path.join(_REPO, 'src', 'Server', 'DfoServer'))
BASE = os.environ.get('S5A9_FORK_BASE', os.environ.get('S5A9_FORK_UPSTREAM', ''))
MANIFEST = os.path.join(_HERE, 'merge3', 'fork-manifest.json')
INTERESTING = ('.cs', '.csproj', '.json', '.js', '.html', '.css', '.sql', '.md', '.sh')


def sha(p):
    h = hashlib.sha256()
    with open(p, 'rb') as f:
        for b in iter(lambda: f.read(1 << 20), b''):
            h.update(b)
    return h.hexdigest()


def walk(root):
    out = {}
    for dirpath, _, files in os.walk(root):
        for fn in files:
            if not fn.lower().endswith(INTERESTING):
                continue
            full = os.path.join(dirpath, fn)
            rel = os.path.relpath(full, root).replace('\\', '/')
            out[rel] = sha(full)
    return out


def build(upstream_root):
    up = walk(upstream_root)
    base = walk(BASE)
    ours = walk(OURS)
    rows = {}
    for rel, oh in ours.items():
        bh, uh = base.get(rel), up.get(rel)
        if bh == oh:
            if uh is not None and uh != oh:
                # 基线里已含我方早期改动 ⇒ 这里"上游与我方不同"多数是上游更旧（删掉了我们的功能）。
                # 取用前必须人工看 diff，不能当"上游更新"直接用。
                rows[rel] = {'status': 'upstream-differs', 'ours': oh, 'upstream': uh, 'base': bh}
            continue
        if bh is None:
            rows[rel] = {'status': 'added', 'ours': oh, 'upstream': uh, 'base': None}
        elif uh is None:
            rows[rel] = {'status': 'forked', 'ours': oh, 'upstream': None, 'base': bh}
        elif uh == oh:
            rows[rel] = {'status': 'same-fork', 'ours': oh, 'upstream': uh, 'base': bh}
        elif uh == bh:
            rows[rel] = {'status': 'forked', 'ours': oh, 'upstream': uh, 'base': bh}
        else:
            rows[rel] = {'status': 'conflict', 'ours': oh, 'upstream': uh, 'base': bh}
    for rel, uh in up.items():
        if rel not in ours and rel not in base:
            rows[rel] = {'status': 'upstream-only', 'ours': None, 'upstream': uh, 'base': None}
    counts = {}
    for r in rows.values():
        counts[r['status']] = counts.get(r['status'], 0) + 1
    doc = {
        'generatedAt': __import__('datetime').datetime.now().isoformat(timespec='seconds'),
        'roots': {'ours': OURS, 'base': BASE, 'upstreamCandidate': upstream_root},
        'counts': counts,
        'protected': sorted(k for k, v in rows.items() if v['status'] in ('forked', 'added', 'conflict')),
        'files': rows,
    }
    os.makedirs(os.path.dirname(MANIFEST), exist_ok=True)
    with open(MANIFEST, 'w', encoding='utf-8') as f:
        json.dump(doc, f, ensure_ascii=False, indent=1, sort_keys=True)
    print('清单已写：', MANIFEST)
    for k in sorted(counts):
        print(f'  {k:14s} {counts[k]}')
    print('受保护文件数（forked+added+conflict）：', len(doc['protected']))
    return doc


def check(candidate_root):
    if not os.path.exists(MANIFEST):
        sys.exit('先跑 --build 生成清单')
    doc = json.load(open(MANIFEST, encoding='utf-8'))
    cand = walk(candidate_root)
    blocked, upstream_updates = [], []
    for rel in doc['protected']:
        rec = doc['files'][rel]
        ch = cand.get(rel)
        if ch is not None and ch != rec['ours']:
            blocked.append((rel, rec['status']))
    for rel, rec in doc['files'].items():
        if rec['status'] == 'upstream-differs' and cand.get(rel, rec['ours']) != rec['ours']:
            upstream_updates.append(rel)
    print(f'候选树：{candidate_root}')
    print(f'会被覆盖的我方文件：{len(blocked)}')
    for rel, st in blocked[:40]:
        print(f'  BLOCK [{st}] {rel}')
    if len(blocked) > 40:
        print(f'  … 另有 {len(blocked) - 40} 条')
    print(f'上游与我方不同、需人工看 diff 再决定的：{len(upstream_updates)}')
    for rel in upstream_updates[:20]:
        print(f'  DIFF  {rel}')
    if blocked:
        print('\n结论：这份候选会覆盖我方改动，**不要**整体覆盖；只做 cherry-pick（见 deploy\\merge3_diffs.py）。')
        return 2
    print('\n结论：候选不含会覆盖我方改动的文件，可安全使用。')
    return 0


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    ap.add_argument('--build', action='store_true')
    ap.add_argument('--check')
    ap.add_argument('--upstream', default=r'E:\95JP-Store-main\Server\DfoServer')
    a = ap.parse_args()
    if a.build:
        build(a.upstream)
    elif a.check:
        sys.exit(check(a.check))
    else:
        ap.print_help()
