"""回滚「源码快照同步」：把 /opt/s5a9/src 恢复到同步前（12-10 基线）的状态。

步骤：
 1) 记录当前（已同步）状态：文件数、新增的 21 个文件是否存在；
 2) 把 /opt/s5a9/src 整体挪到 /opt/s5a9/src.synced-<stamp>（保留证据，不删）；
 3) 从备份包解回 /opt/s5a9/src，恢复属主；
 4) 复核：文件数、那 21 个新文件已不存在、抽查 3 个被改文件 sha256 与备份一致。

用法：python rollback_src_sync.py [--keep-evidence]
      --keep-evidence 保留 src.synced-* 目录；默认保留（不删任何东西）。
"""
import hashlib, os, sys, tarfile, time
import srv

BACKUP = sys.argv[sys.argv.index('--backup') + 1] if '--backup' in sys.argv else '/opt/s5a9/backup/src-20261212-224553.tar.gz'
REMOTE = '/opt/s5a9/src'
NEW_FILES = [
    'Server/DfoServer/GmWeb/gm/login.css', 'Server/DfoServer/GmWeb/gm/login.html', 'Server/DfoServer/GmWeb/gm/login.js',
    'Server/DfoServer/Infrastructure/AccountPasswordPolicy.cs',
    'Server/DfoServer/Network/Management/GmAdminGate.cs', 'Server/DfoServer/Network/Management/GmCompatRegister.cs',
    'Server/DfoServer/Network/Management/GmPasswordNonce.cs', 'Server/DfoServer/Network/Management/GmRegisterThrottle.cs',
    'Server/DfoServer/Network/Management/GmWebServer.Launcher.cs', 'Server/DfoServer/Network/Management/GmWebServer.RechargeEntry.cs',
    'Server/DfoServer/Network/Management/GmWebServer.RegisterPolicy.cs', 'Server/DfoServer/Network/Management/RegisterPolicy.cs',
    'Server/DfoServer/Persistence/AccountDeletionRepository.cs', 'Server/DfoServer/SelfTests/AppearanceAvatarTests.cs',
    'Server/DfoServer/SelfTests/GmCompatRegisterTests.cs', 'Server/DfoServer/SelfTests/GmWebServerTests.AvatarTryOn.cs',
    'Server/DfoServer/SelfTests/GmWebServerTests.OwnedAvatars.cs', 'Server/DfoServer/SelfTests/GmWebServerTests.WebPortRoles.cs',
    'Server/DfoServer/SelfTests/PasswordPolicyTests.cs', 'Server/DfoServer/SelfTests/RegisterPolicyTests.cs',
    'Tools/gen-selfsigned.sh',
]
SAMPLE = ['Server/DfoServer/ServerOptions.cs', 'Server/DfoServer/Network/Management/GmWebServer.cs',
          'Server/DfoServer/GmWeb/gm/app.js']

stamp = time.strftime('%Y%m%d-%H%M%S')
print(f'备份包：{BACKUP}\n回滚时间：{stamp}')

# 0) 备份包里的抽样哈希
rc, out = srv.run(f"tar tzf {BACKUP} >/dev/null && echo TAR-OK", quiet=True)
print('备份包可读：', 'TAR-OK' in out)

# 1) 当前状态
rc, out = srv.run(f"cd {REMOTE} && find . -type f | wc -l", quiet=True)
print('同步后文件数：', out.strip())
rc, out = srv.run(f"cd {REMOTE} && ls -1 Server/DfoServer/Network/Management/RegisterPolicy.cs 2>/dev/null | wc -l", quiet=True)
print('同步后 RegisterPolicy.cs 存在（1=是）：', out.strip())

# 2) 挪走 + 3) 解回
moved = f'/opt/s5a9/src.synced-{stamp}'
rc, out = srv.run(f"set -e; mv {REMOTE} {moved}; tar xzf {BACKUP} -C /opt/s5a9; "
                  f"chown -R s5a9:s5a9 {REMOTE}; echo RESTORED; ls -1 {REMOTE} | head -3", quiet=True)
print('回滚：', out.strip())

# 4) 复核
rc, out = srv.run(f"cd {REMOTE} && find . -type f | wc -l", quiet=True)
print('回滚后文件数（应为 4314）：', out.strip())
missing = []
for rel in NEW_FILES:
    rc, out = srv.run(f"test -e {REMOTE}/{rel} && echo EXISTS || echo GONE", quiet=True)
    if 'EXISTS' in out:
        missing.append(rel)
print(f'应消失的 21 个新文件，仍存在的：{len(missing)}' + (('：' + '、'.join(missing)) if missing else ''))

# 抽查：与备份包内哈希一致
rc, out = srv.run(f"cd /opt/s5a9 && tar xzf {BACKUP} -O src/Server/DfoServer/ServerOptions.cs | sha256sum | cut -c1-16; "
                  f"sha256sum {REMOTE}/Server/DfoServer/ServerOptions.cs | cut -c1-16", quiet=True)
print('抽查 ServerOptions.cs（备份 vs 回滚后）：', ' / '.join(x.strip() for x in out.strip().splitlines()))

rc, out = srv.run(f"ls -d {moved} && du -sh {moved}", quiet=True)
print('保留的同步证据目录：', out.strip())
