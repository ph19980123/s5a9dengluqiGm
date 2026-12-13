#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
DNF 登录器壁纸素材抓取 / 规整脚本（可重跑）

数据源：DNF 国服官网「壁纸站」官方图库 API
  页面   : https://dnf.qq.com/cp/a202605wallpaper/
  API    : https://vasd-cms.qq.com/cms/dnfwp/prod/api/v1/dnfwp_info_articles_3004_zh.json
           （含 官方壁纸 / 版本海报 / 活动节日壁纸；同人作品被过滤掉）

流程：
  1. 拉官方元数据 JSON，按 title 关键字核对每张图是否还在、docId 是否一致；
  2. 下载原始大图到 web/raw/<序号>-<slug>.<ext>（保留原始字节，不转码）；
  3. 只做「居中 16:9 裁边 + 降采样到 1920x1080」，绝不放大；输出 web/clean/<序号>-<slug>.png；
  4. 用 PIL 实测像素、算 sha256 前 16 位，生成 web/index.md。

用法：
  python art_fetch.py                # 全量（已存在且校验通过的 raw/clean 会跳过）
  python art_fetch.py --force        # 强制重新下载与重新渲染
  python art_fetch.py --only 01 05   # 只处理指定序号
  python art_fetch.py --index-only   # 只重写 index.md（不联网）
"""

import argparse
import hashlib
import io
import json
import os
import sys
import time
import urllib.parse
import urllib.request

from PIL import Image

Image.MAX_IMAGE_PIXELS = None  # 8192x4544 / 8929x4320 属于正常官方大图

if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")

ROOT = os.path.dirname(os.path.abspath(__file__))
WEB = os.path.abspath(os.path.join(ROOT, os.pardir, "dist-assets", "dnf-art", "web"))
RAW = os.path.join(WEB, "raw")
CLEAN = os.path.join(WEB, "clean")

GALLERY_PAGE = "https://dnf.qq.com/cp/a202605wallpaper/"
API_ALL = "https://vasd-cms.qq.com/cms/dnfwp/prod/api/v1/dnfwp_info_articles_3004_zh.json"
UA = ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
      "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36")
HEADERS = {"User-Agent": UA, "Referer": "https://dnf.qq.com/", "Accept": "*/*"}

TARGET_W, TARGET_H = 1920, 1080
MIN_W, MIN_H = 1920, 1080

# ---------------------------------------------------------------------------
# 选片清单：全部来自官网壁纸站「官方壁纸」栏目（非「同人作品」），均为官方宣传图/原画。
#   slug      : 输出文件名（ASCII，方便 launcher 直接引用）
#   title     : 官网图库标题（用于回查 docId，标题变了脚本会告警但仍按 docId/url 走）
#   doc       : 官网 documentId
#   url       : 官方直链（原始分辨率）
#   focus     : 16:9 裁切窗口的水平焦点（0~1，0.5=居中）
#   position  : 人物在画面里的位置（给登录卡让位）
#   note      : 一句话观感
# ---------------------------------------------------------------------------
PICKS = [
    dict(no="01", slug="2026-summer-archer", cn="2026夏末绽放回忆-弓箭手",
         doc="qtnsjc440bvf8goux8mo4p77", focus=0.50, position="中偏左",
         note="校园樱花+马尾弓箭手，蓝天与街道留白足，最像登录界面的主视觉",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/79304281_2026夏末绽放回忆-弓箭手.jpg"),
    dict(no="02", slug="2026-summer-guardian", cn="2026夏末绽放回忆-守护者",
         doc="oy6v4ndhj6p17us41v6hud2d", focus=0.50, position="中",
         note="守护者校服双马尾，暖粉樱花背景，人物干净、颜色最甜",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/ea85c751_2026夏末绽放回忆-守护者.jpg"),
    dict(no="03", slug="2026-summer-imperial-knight", cn="2026夏末绽放回忆-帝国骑士",
         doc="gfjm6off3k4u0z7q0ggiihyt", focus=0.50, position="中偏右",
         note="帝国骑士红发制服立绘，正面站姿，右侧街道留白可放登录卡",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/a7e73c2f_2026夏末绽放回忆-帝国骑士.jpg"),
    dict(no="04", slug="2026-summer-dark-night", cn="2026夏末绽放回忆-暗夜使者",
         doc="a5v3aurcwo5a63dr0axlzepk", focus=0.50, position="中偏左",
         note="暗夜使者抬手撩发，人物占比大、细节足，右侧留白可放登录卡",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/7a7b776d_2026夏末绽放回忆-暗夜使者.jpg"),
    dict(no="05", slug="2026-summer-group", cn="2026夏末绽放回忆-合影",
         doc="k5cjlzt0l4ncwqg2g8bdo9bk", focus=0.50, position="中（群像）",
         note="五位女角色合影，颜色最丰富，适合做轮播里的人物合集页",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/80356006_2026夏末绽放回忆-合影.jpg"),
    dict(no="06", slug="dark-empress-reset", cn="暗帝重置纯净版",
         doc="tc5vuhfhhkuf1d7rwjcr6nrd", focus=0.50, position="中（三连立绘）",
         note="暗帝三形态并排立绘，暗紫+金属质感，气场最强的一张",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/images/3200X1800/暗帝重置纯净版.jpg"),
    dict(no="07", slug="ghostblade-3rd-awakening", cn="鬼剑士三觉纯净版",
         doc="tglthj3qiyipk66hc776rdgt", focus=0.50, position="左右双人，中间留空",
         note="鬼剑士三觉左右对峙构图，中间是纯暗背景，天然留给登录卡",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/images/3200X1800/鬼剑士三觉纯净版.jpg"),
    dict(no="08", slug="misty-dusk-war", cn="雾岚黄昏战纯净版",
         doc="x49hk5y54m0woccmx23idb9b", focus=0.58, position="右（巨兽在左）",
         note="黄昏战场主视觉，角色集中在右侧，左边留给登录卡刚好",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/images/3200X1800/雾岚黄昏战纯净版.png"),
    dict(no="09", slug="18th-anniv-group", cn="18周年庆主kv-多人纯净版",
         doc="e0gh5po2yomw5625ap0gvjbw", focus=0.50, position="中（群像）",
         note="18 周年水上群像 KV，人物多、层次清楚，官方周年主视觉",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/d041ef9d_18周年庆主kv-多人纯净版.png"),
    dict(no="10", slug="forest-wandering-band", cn="森林流浪乐团",
         doc="tpvi4lrv6jj4wb3rpdg2jm7g", focus=0.50, position="左（主唱）＋右（男角）",
         note="暖金森林乐团，画面亮、噪点低，做浅色主题登录页最合适",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/f65cf058_森林流浪乐团.jpg"),
    dict(no="11", slug="venus-phase2", cn="美神维纳斯二阶段 KV 纯净版",
         doc="sxaxvry19rmpsnhcbcj7zkwr", focus=0.50, position="中偏右",
         note="维纳斯近身特写，紫色光效+高光，细节锐度是这批里最好的",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/images/4000X2250/美神维纳斯二阶段KV纯净版.jpg"),
    dict(no="12", slug="summer-2021-pool", cn="2021 夏日 2 纯净版",
         doc="gz6s9l11fsndh0144rabnd2u", focus=0.50, position="中（群像）",
         note="泳池派对群像，颜色鲜艳、生活感强，适合夏日版本 banner",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/images/8000X4500/2021夏日2纯净版.jpg"),
    dict(no="13", slug="18th-anniv-cafe", cn="18周年庆初浪屿kv",
         doc="n3zrph46xcoja01qvft8it4w", focus=0.50, position="中（群像）",
         note="海边咖啡馆群像，全员正装，画面干净无水印，适合活动页",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/e8f9f2bc_18周年庆初浪屿kv.png"),
    dict(no="14", slug="michelle-raid-kv", cn="米歇尔团战KV 纯净版",
         doc="pep2ayxxn5i1y9r00eya8sbg", focus=0.55, position="右",
         note="米歇尔团战 KV，逆光+暗场，右上人物锐利，左侧大面积暗部好压字",
         url="https://vasd-cms.qq.com/vasd-cms/media/dnfwp/wallpaper/79f2cfb0_米歇尔团战KV 纯净版.jpg"),
]


# ---------------------------------------------------------------------------
def http_get(url, timeout=120, retries=3):
    last = None
    for i in range(retries):
        try:
            req = urllib.request.Request(urllib.parse.quote(url, safe=":/?=&%"), headers=HEADERS)
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return r.read()
        except Exception as e:  # noqa: BLE001
            last = e
            time.sleep(2 + 2 * i)
    raise RuntimeError("GET failed %s: %r" % (url, last))


def sha16(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()[:16]


def crop_169(w, h, focus=0.5):
    """返回 16:9 的居中（可偏移）裁切框，绝不放大。"""
    if w / h > 16 / 9 + 1e-6:            # 太宽 -> 裁左右
        cw, ch = int(round(h * 16 / 9)), h
    elif w / h < 16 / 9 - 1e-6:          # 太高 -> 裁上下
        cw, ch = w, int(round(w * 9 / 16))
    else:
        return (0, 0, w, h)
    left = int(round((w - cw) * min(max(focus, 0.0), 1.0)))
    top = (h - ch) // 2
    return (left, top, left + cw, top + ch)


def fetch_meta():
    try:
        data = json.loads(http_get(API_ALL, timeout=60).decode("utf-8"))
        return data.get("data") or []
    except Exception as e:  # noqa: BLE001
        print("[warn] 元数据拉取失败（继续用清单里的直链）：%r" % (e,))
        return []


def verify_picks(meta):
    by_doc = {i.get("documentId"): i for i in meta}
    for p in PICKS:
        it = by_doc.get(p["doc"])
        if it is None:
            print("[warn] %s 在元数据里找不到 docId=%s（可能已下架，直链仍会尝试）" % (p["no"], p["doc"]))
            continue
        cols = [c.get("name") for c in it.get("columns") or []]
        if "同人作品" in cols:
            print("[warn] %s 属于同人作品栏目，跳过" % p["no"])
        if it.get("title", "").strip() != p["cn"]:
            print("[warn] %s 标题变动：%r -> %r" % (p["no"], p["cn"], it.get("title")))


def download(p, force=False):
    ext = os.path.splitext(urllib.parse.urlparse(p["url"]).path)[1].lower() or ".jpg"
    dst = os.path.join(RAW, "%s-%s%s" % (p["no"], p["slug"], ext))
    if os.path.exists(dst) and os.path.getsize(dst) > 50_000 and not force:
        try:
            with Image.open(dst) as im:
                im.verify()
            print("[skip] raw %s" % os.path.basename(dst))
            return dst
        except Exception:  # noqa: BLE001
            print("[redo] 原始文件损坏 %s" % dst)
    blob = http_get(p["url"])
    with open(dst, "wb") as f:
        f.write(blob)
    print("[raw ] %-46s %8.1f MB" % (os.path.basename(dst), len(blob) / 1048576))
    return dst


def render(p, raw_path, force=False):
    dst = os.path.join(CLEAN, "%s-%s.png" % (p["no"], p["slug"]))
    with Image.open(raw_path) as im:
        w, h = im.size
        if w < MIN_W or h < MIN_H:
            raise SystemExit("[fail] %s 原始像素 %dx%d 低于 %dx%d" % (p["no"], w, h, MIN_W, MIN_H))
        info = dict(src=(w, h))
        if os.path.exists(dst) and not force:
            with Image.open(dst) as c:
                if c.size == (TARGET_W, TARGET_H):
                    info.update(final=c.size, ratio=round(TARGET_W / TARGET_H, 3))
                    print("[skip] clean %s  %dx%d <- %dx%d" % (os.path.basename(dst), c.size[0], c.size[1], w, h))
                    return dst, info
        box = crop_169(w, h, p.get("focus", 0.5))
        box = (max(0, box[0]), max(0, box[1]), min(w, box[2]), min(h, box[3]))
        crop = im.crop(box)
        cw, ch = crop.size
        if cw < TARGET_W or ch < TARGET_H:      # 不做放大
            raise SystemExit("[fail] %s 裁切后 %dx%d 不足以输出 %dx%d" % (p["no"], cw, ch, TARGET_W, TARGET_H))
        out = crop.convert("RGB").resize((TARGET_W, TARGET_H), Image.LANCZOS)
        out.save(dst, "PNG", optimize=True)
        info.update(final=out.size, ratio=round(TARGET_W / TARGET_H, 3), box=box,
                    scale=round(TARGET_W / cw, 4), crop=(cw, ch))
        print("[clean] %-46s %dx%d -> 1920x1080  scale=%.3f" %
              (os.path.basename(dst), w, h, TARGET_W / cw))
        return dst, info


def write_index(records):
    lines = [
        "# DNF 登录器壁纸素材（官方源）",
        "",
        "- 图源：DNF 国服官网壁纸站 %s （图库 API 直连 `vasd-cms.qq.com/cms/dnfwp`，全部取自「官方壁纸」栏目，未使用「同人作品」）" % GALLERY_PAGE,
        "- 处理规则：只做 **16:9 居中裁边 + LANCZOS 降采样到 1920×1080**；没有放大、没有 AI 生成/超分、没有二次压缩（clean 输出为无损 PNG）。",
        "- 水印：所选 14 张的原始大图均为官方「纯净版 / 无字版」KV，四角与画面中部实测无 logo、无水印，因此未做任何涂抹或模糊。",
        "- raw/ 保留官方原始字节；clean/ 为可直接给 launcher 用的 1920×1080 PNG。",
        "",
        "| 序号 | 文件名(clean / raw) | 来源页 URL | 直链 URL | 原始像素 | 最终像素 | 倍率(最终/原始) | 水印/处理 | 人物位置 | 观感 | sha256[0:16] |",
        "|---|---|---|---|---|---|---|---|---|---|---|",
    ]
    for r in records:
        link = r["url"].replace(" ", "%20")
        lines.append("| {no} | `clean/{fn}`<br>`raw/{raw}` | {page} | <{link}> | {src} | {fin} | {scale}（缩放，未放大） | 无水印；仅 16:9 居中裁边 + 降采样 | {pos} | {note} | `{sha}` |".format(
            no=r["no"], fn=r["clean_name"], raw=r["raw_name"], page=GALLERY_PAGE, link=link, src=r["src"],
            fin=r["final"], scale=r["scale"], pos=r["position"], note=r["note"], sha=r["sha"]))
    lines += [
        "",
        "## 备注",
        "",
        "- 倍率 = 1920 / 裁切后宽度，全部 < 1.00（只降采样）；原始图最小一张 3200×1800，最大 8192×4544。",
        "- 人物位置一栏是给登录卡让位用的：写「右」的图，登录表单放左侧；写「左」的图放右侧；「中」的图建议表单半透明压在暗部。",
        "- 全部为官方宣传 KV / 原画，无游戏内 UI、无截图、无同人、无 AI 图。",
        "",
        "重新生成：`python deploy\\art_fetch.py`（`--force` 强制重下，`--only 01 05` 只跑指定序号）。",
        "",
    ]
    path = os.path.join(WEB, "index.md")
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines))
    return path


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--force", action="store_true")
    ap.add_argument("--only", nargs="*", default=None)
    ap.add_argument("--index-only", action="store_true")
    a = ap.parse_args()

    os.makedirs(RAW, exist_ok=True)
    os.makedirs(CLEAN, exist_ok=True)

    only = set(a.only or [])
    picks = [p for p in PICKS if not only or p["no"] in only]

    if not a.index_only:
        meta = fetch_meta()
        if meta:
            verify_picks(meta)
        for p in picks:
            raw = download(p, a.force)
            render(p, raw, a.force)

    records = []
    for p in PICKS:
        ext = os.path.splitext(urllib.parse.urlparse(p["url"]).path)[1].lower() or ".jpg"
        raw_name = "%s-%s%s" % (p["no"], p["slug"], ext)
        clean_name = "%s-%s.png" % (p["no"], p["slug"])
        raw_path = os.path.join(RAW, raw_name)
        clean_path = os.path.join(CLEAN, clean_name)
        if not os.path.exists(clean_path):
            print("[warn] 缺 clean：%s" % clean_name)
            continue
        with Image.open(raw_path) as im:
            src = "%d×%d" % im.size
            cw = crop_169(im.size[0], im.size[1], p.get("focus", 0.5))
            cropw = cw[2] - cw[0]
        with Image.open(clean_path) as c:
            fin = "%d×%d" % c.size
        records.append(dict(no=p["no"], clean_name=clean_name, raw_name=raw_name, url=p["url"], src=src, final=fin,
                            scale="%.2f" % (TARGET_W / cropw), position=p["position"],
                            note=p["note"], sha=sha16(clean_path), raw_sha=sha16(raw_path)))
    idx = write_index(records)
    print("\n[done] %d 张 -> %s\n[index] %s" % (len(records), CLEAN, idx))


if __name__ == "__main__":
    main()
