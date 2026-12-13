# -*- coding: utf-8 -*-
"""npk_extract.py —— DNF ImagePacks2 通用美术提取器（纯标准库）。

三种模式：
  --list  NPK [--count N]                列出 NPK 内所有 *.img：帧数 / 最大帧尺寸（按面积降序）
  --dump  NPK IMG --frame N --png OUT    导单帧为 PNG（调色板 / 直接色 / DDS 均可）
  --scan  NPK --top 12 --min-area 300000 --png-dir DIR
                                         自动挑面积最大的若干 IMG，各导第 0 帧，并写 JSON

只读客户端目录；写入只发生在 --png / --png-dir / --jobs-json 指定的路径。
解码复用 npk_probe.py 的 v2/v4/v6 实现；本文件新增 v5（zlib 流内嵌 DDS：DXT1/3/5 + A8R8G8B8）。
"""
import argparse
import hashlib
import json
import os
import struct
import sys
import time
import zlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import npk_probe as P  # noqa: E402

DDS_MAGIC = b"DDS "
MAX_SIDE = 8192
MAX_PIXELS = 40 * 1024 * 1024
TYPE_1555, TYPE_4444, TYPE_8888, TYPE_LINK = 0x0E, 0x0F, 0x10, 0x11
TYPE_DDS = 0x14

_i32 = lambda b, at: struct.unpack_from("<i", b, at)[0]


# ---------------------------------------------------------------- DDS / DXT
def _rgb565_table():
    tbl = []
    for c in range(65536):
        r = (c >> 11) & 31
        g = (c >> 5) & 63
        b = c & 31
        tbl.append(((r * 255) // 31, (g * 255) // 63, (b * 255) // 31))
    return tbl


_RGB565 = None


def _dxt_color_block(rgb565, out, ow, ox, oy, c0, c1, bits, four_color_alpha=None):
    if _RGB565 is None:
        pass
    p0 = rgb565(c0)
    p1 = rgb565(c1)
    if c0 > c1 or four_color_alpha is not None:
        if c0 > c1:
            p2 = ((2 * p0[0] + p1[0]) // 3, (2 * p0[1] + p1[1]) // 3, (2 * p0[2] + p1[2]) // 3)
            p3 = ((p0[0] + 2 * p1[0]) // 3, (p0[1] + 2 * p1[1]) // 3, (p0[2] + 2 * p1[2]) // 3)
            a3 = 255
        else:
            p2 = ((p0[0] + p1[0]) // 2, (p0[1] + p1[1]) // 2, (p0[2] + p1[2]) // 2)
            p3 = (0, 0, 0)
            a3 = 0 if four_color_alpha is None else 255
        pal = ((p0, 255), (p1, 255), (p2, 255), (p3, a3))
    else:
        p2 = ((p0[0] + p1[0]) // 2, (p0[1] + p1[1]) // 2, (p0[2] + p1[2]) // 2)
        pal = ((p0, 255), (p1, 255), (p2, 255), ((0, 0, 0), 0))
    for py in range(4):
        y = oy + py
        if y >= ow:
            continue
        row = (ox + y * ow) * 4
        base = py * 4
        for px in range(4):
            x = ox + px
            if x >= ow:
                continue
            idx = (bits >> (base + px * 2)) & 3
            col, alpha = pal[idx]
            at = row + px * 4
            out[at] = col[0]
            out[at + 1] = col[1]
            out[at + 2] = col[2]
            out[at + 3] = alpha


def _rgb565_fn(c):
    r = (c >> 11) & 31
    g = (c >> 5) & 63
    b = c & 31
    return ((r * 255) // 31, (g * 255) // 63, (b * 255) // 31)


def dxt_decode(data, w, h, fmt):
    """fmt: DXT1 / DXT3 / DXT5 -> RGBA bytes；失败返回 None。"""
    bw = (w + 3) // 4
    bh = (h + 3) // 4
    need = bw * bh * (8 if fmt == "DXT1" else 16)
    if len(data) < need:
        return None
    out = bytearray(w * h * 4)
    pos = 0
    for by in range(bh):
        oy = by * 4
        for bx in range(bw):
            ox = bx * 4
            if fmt == "DXT1":
                c0, c1, bits = struct.unpack_from("<HHI", data, pos)
                pos += 8
                _dxt_color_block(_rgb565_fn, out, w, ox, oy, c0, c1, bits)
            elif fmt == "DXT3":
                alpha = data[pos:pos + 8]
                c0, c1, bits = struct.unpack_from("<HHI", data, pos + 8)
                pos += 16
                _dxt_color_block(_rgb565_fn, out, w, ox, oy, c0, c1, bits, four_color_alpha=True)
                # 覆盖 alpha：4 位 ×17
                for py in range(4):
                    y = oy + py
                    if y >= h:
                        continue
                    for px in range(4):
                        x = ox + px
                        if x >= w:
                            continue
                        byte = alpha[py * 2 + (px // 2)]
                        nib = (byte >> 4) & 0xF if px % 2 == 0 else byte & 0xF
                        out[(y * w + x) * 4 + 3] = nib * 17
            else:  # DXT5
                a0, a1 = data[pos], data[pos + 1]
                abits = int.from_bytes(data[pos + 2:pos + 8], "little")
                pos += 8
                c0, c1, bits = struct.unpack_from("<HHI", data, pos)
                pos += 8
                _dxt_color_block(_rgb565_fn, out, w, ox, oy, c0, c1, bits, four_color_alpha=True)
                if a0 > a1:
                    table = [a0, a1] + [((7 - i) * a0 + i * a1) // 7 for i in range(1, 7)]
                else:
                    table = [a0, a1] + [((5 - i) * a0 + i * a1) // 5 for i in range(1, 5)] + [0, 255]
                for py in range(4):
                    y = oy + py
                    if y >= h:
                        continue
                    for px in range(4):
                        x = ox + px
                        if x >= w:
                            continue
                        idx = (abits >> ((py * 4 + px) * 3)) & 7
                        out[(y * w + x) * 4 + 3] = table[idx]
    return bytes(out)


def dds_decode(payload):
    """解析 DDS 载荷 -> dict(w,h,rgba) 或 None。"""
    if len(payload) < 128 or payload[:4] != DDS_MAGIC:
        return None
    h = _i32(payload, 12)
    w = _i32(payload, 16)
    pf_flags = _i32(payload, 80)
    fourcc = payload[84:88]
    bits = _i32(payload, 88)
    if not (0 < w <= MAX_SIDE and 0 < h <= MAX_SIDE) or w * h > MAX_PIXELS:
        return None
    npx = w * h
    body = payload[128:]
    if fourcc in (b"DXT1", b"DXT3", b"DXT5"):
        rgba = dxt_decode(body, w, h, fourcc.decode())
        return {"w": w, "h": h, "rgba": rgba} if rgba else None
    if pf_flags & 0x40 and bits == 32:  # RGB(A) 掩码格式
        rmask = _i32(payload, 92)
        gmask = _i32(payload, 96)
        bmask = _i32(payload, 100)
        amask = _i32(payload, 104)
        if len(body) < npx * 4:
            return None
        rgba = bytearray(npx * 4)
        for i in range(npx):
            v = struct.unpack_from("<I", body, i * 4)[0]
            rgba[i * 4] = (v & rmask) * 255 // (rmask or 1) if rmask else 0
            rgba[i * 4 + 1] = (v & gmask) * 255 // (gmask or 1) if gmask else 0
            rgba[i * 4 + 2] = (v & bmask) * 255 // (bmask or 1) if bmask else 0
            rgba[i * 4 + 3] = (v & amask) * 255 // (amask or 1) if amask else 255
        return {"w": w, "h": h, "rgba": bytes(rgba)}
    return None


# ---------------------------------------------------------------- v5 流内嵌
def _v5_raw_dims(blob, idx_end, raw_len):
    """在 v5 索引区里找 raw_len 对应记录的 w/h：记录形如 [1,type,帧号,压缩长度,raw,w,h]。"""
    for at in range(32, idx_end - 12, 4):
        if _i32(blob, at) != raw_len:
            continue
        w = _i32(blob, at + 4)
        h = _i32(blob, at + 8)
        if 0 < w <= MAX_SIDE and 0 < h <= MAX_SIDE and w * h <= MAX_PIXELS:
            if w * h * 2 == raw_len or w * h * 4 == raw_len or w * h == raw_len:
                return w, h
    return None, None


def _inflate_at(blob, at, limit, require_eof=True):
    try:
        d = zlib.decompressobj()
        out = d.decompress(blob[at:at + limit], 64 << 20)
    except zlib.error:
        return None, 0
    used = len(blob[at:at + limit]) - len(d.unused_data) if d.eof else 0
    if require_eof and not d.eof:
        return None, 0
    return out, used


def img_meta(blob):
    """返回 dict(version, count, frames=[{i,kind,w,h,type,comp,size,keyx,keyy,cw,ch}])。"""
    if len(blob) < 32 or blob[:15] != b"Neople Img File":
        return None
    version = _i32(blob, 24)
    idx_len = _i32(blob, 16)
    count = _i32(blob, 28)
    if count <= 0 or count > 100000:
        return None
    if version in (2, 4, 6):
        pos = 32
        if version == 4:
            pos += 4 + _i32(blob, pos) * 4
        elif version == 6:
            groups = _i32(blob, pos)
            pos += 4
            for _ in range(max(0, min(groups, 256))):
                pos += 4 + _i32(blob, pos) * 4
        if pos + idx_len > len(blob):
            return None
        frames = []
        p = pos
        data = pos + idx_len
        for i in range(count):
            if p + 8 > pos + idx_len:
                return None
            t = _i32(blob, p)
            if t == TYPE_LINK:
                frames.append({"i": i, "kind": "link", "target": _i32(blob, p + 4)})
                p += 8
                continue
            comp = _i32(blob, p + 4)
            w = _i32(blob, p + 8)
            h = _i32(blob, p + 12)
            size = _i32(blob, p + 16)
            if comp != 6:
                size = w * h * (4 if t == TYPE_8888 else 2)
            frames.append({"i": i, "kind": "pix", "type": t, "comp": comp, "w": w, "h": h,
                           "size": size, "off": data, "keyx": _i32(blob, p + 20),
                           "keyy": _i32(blob, p + 24), "cw": _i32(blob, p + 28) or w,
                           "ch": _i32(blob, p + 32) or h})
            data += size
            p += 36
        return {"version": version, "count": count, "frames": frames, "idx_end": pos + idx_len}

    if version != 5:
        return None
    # v5：索引长度不可靠，按 zlib 流顺序走，最多 count 条
    start = 32 + max(0, idx_len)
    at = None
    for cand in range(start, min(len(blob) - 2, start + 65536)):
        if blob[cand] != 0x78 or blob[cand + 1] not in (0x01, 0x9C, 0xDA):
            continue
        out, used = _inflate_at(blob, cand, 1 << 20, require_eof=False)
        if out and used:
            at = cand
            break
    if at is None:
        return None
    frames = []
    cur = at
    for i in range(count):
        out, used = _inflate_at(blob, cur, len(blob) - cur)
        if not out or not used:
            break
        f = {"i": i, "kind": "pix", "comp": 6, "size": used, "off": cur,
             "keyx": 0, "keyy": 0}
        if out[:4] == DDS_MAGIC and len(out) >= 128:
            w = _i32(out, 16)
            h = _i32(out, 12)
            f.update({"type": TYPE_DDS, "w": w, "h": h, "cw": w, "ch": h, "raw": len(out)})
        else:
            w, h = _v5_raw_dims(blob[:32 + max(0, idx_len)], idx_end=32 + max(0, idx_len), raw_len=len(out))
            if w is None:
                f.update({"type": -1, "w": 0, "h": 0, "raw": len(out), "note": "v5 原始帧尺寸未识别"})
            else:
                ftype = TYPE_8888 if len(out) == w * h * 4 else TYPE_1555
                f.update({"type": ftype, "w": w, "h": h, "cw": w, "ch": h, "raw": len(out)})
        frames.append(f)
        cur += used
    return {"version": 5, "count": count, "frames": frames, "idx_end": start}


def frame_rgba(blob, meta, index):
    """解出第 index 帧 -> dict(w,h,rgba) 或 None。"""
    frames = meta["frames"]
    if not frames:
        return None
    if index < 0:
        return None
    if meta["version"] in (2, 4, 6):
        got = P.img_frame(blob, index)
        return got
    # v5：链接帧最多跟 32 跳
    hops = 0
    while index < len(frames) and frames[index]["kind"] == "link":
        index = frames[index]["target"]
        hops += 1
        if hops > 32:
            return None
    if not 0 <= index < len(frames):
        return None
    f = frames[index]
    out, used = _inflate_at(blob, f["off"], f["size"] + 64)
    if not out:
        return None
    if f["type"] == TYPE_DDS:
        return dds_decode(out)
    w, h, ftype = f["w"], f["h"], f["type"]
    if not w or not h:
        return None
    npx = w * h
    if ftype == TYPE_8888:
        direct = out[:npx * 4]
        return {"w": w, "h": h, "rgba": P._direct(TYPE_8888, direct, npx)}
    if ftype == TYPE_1555:
        return {"w": w, "h": h, "rgba": P._direct(TYPE_1555, out[:npx * 2], npx)}
    if ftype == TYPE_4444:
        return {"w": w, "h": h, "rgba": P._direct(TYPE_4444, out[:npx * 2], npx)}
    return None


def img_frames_summary(blob):
    """(版本, 帧数, 最大帧 w,h, 全部帧尺寸列表)。"""
    meta = img_meta(blob)
    if not meta:
        return None
    dims = []
    for f in meta["frames"]:
        if f["kind"] == "pix" and f.get("w"):
            dims.append((f["w"] * f["h"], f["w"], f["h"]))
    best = max(dims) if dims else (0, 0, 0)
    return {"version": meta["version"], "count": meta["count"], "frames": len(meta["frames"]),
            "area": best[0], "w": best[1], "h": best[2], "dims": dims, "meta": meta}


# ---------------------------------------------------------------- 入口
def _open_npk(path, root=None):
    if not os.path.exists(path) and root:
        cand = os.path.join(root, path)
        if os.path.exists(cand):
            path = cand
    return path, P.npk_open(path)


def cmd_list(npk, root, limit):
    path, (blob, entries) = _open_npk(npk, root)
    print("NPK: %s (%d 个 img, %.1f MB)" % (path, len(entries), os.path.getsize(path) / 1048576.0))
    rows = []
    for name, (off, size) in entries.items():
        info = img_frames_summary(blob[off:off + size])
        if not info:
            rows.append((0, 0, 0, name, -1, 0, 0))
            continue
        rows.append((info["area"], info["w"], info["h"], name, info["version"], info["count"], info["frames"]))
    rows.sort(reverse=True)
    print("%-6s %-10s %-6s %-4s %s" % ("面积", "尺寸", "帧数", "版本", "IMG 路径"))
    for area, w, h, name, ver, cnt, nframes in rows[:limit]:
        print("%-9d %-10s %-6d v%-3d %s" % (area, "%dx%d" % (w, h) if w else "-", cnt, ver, name))


def cmd_dump(npk, img_name, frame, png_path, root):
    path, (blob, entries) = _open_npk(npk, root)
    key = None
    for name in entries:
        if name == img_name or name.lower() == img_name.lower():
            key = name
            break
    if key is None:
        norm = img_name.replace("\\", "/").lstrip("/")
        for name in entries:
            if name.endswith(norm) or norm.endswith(name):
                key = name
                break
    if key is None:
        print("找不到 IMG：%s" % img_name)
        sys.exit(2)
    off, size = entries[key]
    sub = blob[off:off + size]
    meta = img_meta(sub)
    got = frame_rgba(sub, meta, frame)
    if not got:
        print("解码失败：%s 帧 %d（版本 %s）" % (key, frame, meta["version"] if meta else "?"))
        sys.exit(3)
    data = P.png_bytes(got["rgba"], got["w"], got["h"])
    os.makedirs(os.path.dirname(os.path.abspath(png_path)), exist_ok=True)
    with open(png_path, "wb") as fh:
        fh.write(data)
    print("OK %s 帧%d %dx%d -> %s (%d bytes, sha256=%s)" % (
        key, frame, got["w"], got["h"], png_path, len(data), hashlib.sha256(data).hexdigest()[:16]))


NPK_SHORT = {
    "sprite_interface.NPK": "interface",
    "sprite_interface2_comiccut.NPK": "comiccut",
    "sprite_map_cutscene.NPK": "map_cutscene",
    "sprite_worldmap.NPK": "worldmap",
    "sprite_character_swordman_effect_cutin.NPK": "swordman_cutin",
    "sprite_character_priest_effect_cutin.NPK": "priest_cutin",
    "sprite_character_mage_effect_cutin.NPK": "mage_cutin",
    "sprite_character_knight_effect_cutin.NPK": "knight_cutin",
}


def cmd_scan(npk, root, top, min_area, png_dir, jobs_json, frame):
    path, (blob, entries) = _open_npk(npk, root)
    base = os.path.basename(path)
    short = NPK_SHORT.get(base, base.replace("sprite_", "").replace(".NPK", ""))
    cands = []
    for name, (off, size) in entries.items():
        info = img_frames_summary(blob[off:off + size])
        if not info or info["area"] < min_area:
            continue
        cands.append((info["area"], name, info, off, size))
    cands.sort(reverse=True)
    os.makedirs(png_dir, exist_ok=True)
    done = []
    for area, name, info, off, size in cands[:top]:
        sub = blob[off:off + size]
        t0 = time.time()
        got = frame_rgba(sub, info["meta"], frame)
        if not got:
            print("  跳过（解码失败）%s" % name)
            continue
        flat = name.replace("/", "_").replace("\\", "_")
        fname = "%s__%s__f%d.png" % (short, flat, frame)
        out_path = os.path.join(png_dir, fname)
        data = P.png_bytes(got["rgba"], got["w"], got["h"])
        with open(out_path, "wb") as fh:
            fh.write(data)
        rec = {"npk": base, "img": name, "frame": frame, "w": got["w"], "h": got["h"],
               "area": got["w"] * got["h"], "file": fname, "bytes": len(data),
               "sha256": hashlib.sha256(data).hexdigest(), "version": info["version"],
               "secs": round(time.time() - t0, 2)}
        done.append(rec)
        print("  %-58s %4dx%-4d %7dpx  %.1fs  %s" % (fname[:58], got["w"], got["h"],
                                                     got["w"] * got["h"], rec["secs"], rec["sha256"][:12]))
    if jobs_json:
        old = []
        if os.path.exists(jobs_json):
            try:
                old = json.load(open(jobs_json, encoding="utf-8"))
            except Exception:
                old = []
        old = [r for r in old if not (r["npk"] == base and r["frame"] == frame)]
        old.extend(done)
        with open(jobs_json, "w", encoding="utf-8") as fh:
            json.dump(old, fh, ensure_ascii=False, indent=1)
    print("NPK %s：候选 %d 个（>=%d px），导出 %d 张" % (base, len(cands), min_area, len(done)))
    return done


def main(argv=None):
    ap = argparse.ArgumentParser(description="DNF ImagePacks2 美术提取器")
    ap.add_argument("--root", default=os.environ.get("DFO_IMAGEPACKS2", ""), help="ImagePacks2 目录")
    ap.add_argument("--list", metavar="NPK")
    ap.add_argument("--count", type=int, default=40, help="--list 显示条数")
    ap.add_argument("--dump", nargs=2, metavar=("NPK", "IMG"))
    ap.add_argument("--frame", type=int, default=0)
    ap.add_argument("--png", help="--dump 输出 PNG 路径")
    ap.add_argument("--scan", metavar="NPK")
    ap.add_argument("--top", type=int, default=12)
    ap.add_argument("--min-area", type=int, default=300000)
    ap.add_argument("--png-dir", default=".")
    ap.add_argument("--jobs-json", default="")
    args = ap.parse_args(argv)
    if args.list:
        cmd_list(args.list, args.root, args.count)
        return 0
    if args.dump:
        npk, img = args.dump
        if not args.png:
            print("--dump 需要 --png")
            return 2
        cmd_dump(npk, img, args.frame, args.png, args.root)
        return 0
    if args.scan:
        cmd_scan(args.scan, args.root, args.top, args.min_area, args.png_dir, args.jobs_json, args.frame)
        return 0
    ap.print_help()
    return 1


if __name__ == "__main__":
    sys.exit(main())
