#!/usr/bin/env python3
"""平板收发：在局域网里接收 EhViewer 发来的漫画，解压（可选自动识别原文），翻译后打包回填，等平板取回。

用法：
  python tablet_bridge.py --root 漫画根目录 [--port 38765] [--ocr]

收到的漫画放在 漫画根目录\\批次\\{gid}-[标题]\\{gid}.cbz（和 ComicInfo.xml），解压到 漫画根目录\\批次\\{gid}\\，
和作品列表扫描、manga-translator-ui 用的结构一样。翻好文字后点「渲染并送回」：用 manga-translator-ui 的
「导入翻译并渲染」把译文嵌进图里，放进 {gid}\\manga_translator_work\\result，再按 cbz-refill 的规则写回 {gid}.cbz：
译图不到原图 65% 时只保留译图（重新编号），否则逐页替换。已经自己渲染好的，点「直接打包送回」只做后半步。

通信（HTTP，端口默认 38765，同一端口的 UDP 用来让平板自动找到电脑）：
  POST /pair                              配对码换取令牌
  GET  /api/info | /api/folders           电脑信息、批次文件夹
  GET|POST /api/locate                    查询 gid / 同本作品在电脑上已存在的批次文件夹
  PUT  /api/items/{gid}/files/{name}      上传 {gid}.cbz、ComicInfo.xml（?folder=批次&dir=作品文件夹名&title=标题），边收边显示进度
  POST /api/items/{gid}/received          文件传完，开始解压
  GET  /api/items?gids=1,2                状态
  GET  /api/ready                         所有已打包待取回的作品（不含已移出记录，供平板发现修正后重新打包的译本）
  GET  /api/items/{gid}/result            取回打包好的 cbz
  POST /api/items/{gid}/taken             平板已取回
  DELETE /api/items/{gid}                 平板撤销（文件留着，只是不再出现在列表里）
  /local/*                                只接受本机（EXE 界面）的请求：列表、已移出记录、恢复、彻底清除、渲染、打包送回、停止、移出列表、换配对码

识别原文和渲染可以中途停止（或程序关掉时被打断），下次再点同一个按钮从没做完的页接着做：
manga-translator-ui 不加 --overwrite 时会跳过已经有结果的页；渲染每页单独一批（batch_size=1），做完一页就落盘。
"""
from __future__ import annotations

import argparse
import ctypes
import hashlib
import hmac
import json
import math
import os
import re
import secrets
import shutil
import socket
import subprocess
import sys
import threading
import time
import tomllib
import unicodedata
import zipfile
from datetime import datetime
from difflib import SequenceMatcher
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from io import BytesIO
from pathlib import Path
from queue import Queue
from urllib.parse import parse_qs, unquote, urlparse
try:
    from PIL import Image
except Exception:
    Image = None

ROOT = Path(__file__).resolve().parent
CONFIG_PATH = ROOT / "config.toml"
STATE_PATH = ROOT / "tablet_state.json"
CACHE_DIR = ROOT / "cache"
LOG_DIR = ROOT / "logs"
VERSION = 1
DISCOVER = b"EHV-TABLET-DISCOVER"
IMAGE_EXTS = {".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".avif", ".jxl"}
TMP_CROP = re.compile(r"^tmp-\d+-r\d+\.\w+$", re.I)   # 翻译工具修图时留下的小裁切图，不是正文页
SKIP_DIRS = {"已上传", "老文件", "att-mz", "tests", "pipeline_backups"}
NON_BATCH_LOCATE_DIRS = {"漫画导读", "漫画导读原材料", "漫画导读资料汇总", "scratch", "v3"}
DATE_FOLDER_RE = re.compile(r"^\s*(?:(?:19|20)\d{2}[-._]\d{1,2}[-._]\d{1,2}|(?:19|20)\d{6})(?:$|[^\d])")
SPECIAL_RATIO = 0.65
BAD_CHARS = re.compile(r'[<>:"/\\|?*\x00-\x1f]')
GID_RE = re.compile(r"-?\d+")
WORK_DIR_RE = re.compile(r"^(-?\d+)-")
CHINESE_TITLE_RE = re.compile(
    r"中国翻訳|中国翻译|中國翻譯|中国語|中国语|中國語|中国版|中國版|中文化|中文版|中文|中字|汉化|漢化|简中|簡中|繁中|简体中文|繁體中文|简体|繁體|机翻|機翻|嵌字|\bchinese\b|\bchs\b|\bcht\b",
    re.I,
)

# 同本漫画聚合：解析 [社团 (作者)] 书名 (原作) [语言/版本]，提取核心书名与作者；结合封面感知哈希聚类
_LEAD_AUTHOR_RE = re.compile(r"^\s*(?:[\(（][^\)）]*[\)）]\s*)*\[([^\]]+)\]\s*(.*)$")
_CIRCLE_AUTHOR_RE = re.compile(r"^(.*?)\s*[\(（]([^()（）]+)[\)）]\s*$")
_BRACKET_TAG_RE = re.compile(r"[\[\(【（][^\]\)】）]*[\]\)】）]")
_NORM_PUNCT_RE = re.compile(r"[\s\-_~〜～・:：!！?？。、,.…『』「」\"'#▼♡♥☆★♪/\\|]+")
_NUM_TOKEN_RE = re.compile(r"\d+(?:\.\d+)?")
_SEQ_MARK_RE = re.compile(
    r"前編|後編|中編|前篇|后篇|後篇|上巻|下巻|中巻|上篇|下篇|総集編|总集编|最終話|最终话|最終回|最终回|番外|外伝|外传|続|续|壱|弐|参|肆|伍|陸|漆|捌|玖|拾|第一章|第二章|第三章|第四章|第五章|第六章|第七章|第八章|第九章|第十章|特典|資料集|资料集|小冊子|小册子|合集"
)
_COVER_HASH_VER = 1
_DCT8_32 = [
    [(math.sqrt(1.0 / 32) if k == 0 else math.sqrt(2.0 / 32)) * math.cos(math.pi * (2 * n + 1) * k / 64.0)
     for n in range(32)]
    for k in range(8)
]


def has_chinese_tag(text: str | None) -> bool:
    """判断标题/目录名是否包含汉化或中文标记（简繁英）。"""
    return bool(text and CHINESE_TITLE_RE.search(text))


def _norm_key(s: str) -> str:
    return _NORM_PUNCT_RE.sub("", unicodedata.normalize("NFKC", s or "").lower())


def _parse_work_identity(title: str) -> tuple[set[str], str, list[str], tuple[str, ...]]:
    """从标题中提取 (作者/社团规范名集合, 核心书名规范串, 书名中的数字序列, 篇章/上下/总集标记)。"""
    t = unicodedata.normalize("NFKC", title or "").strip()
    authors: set[str] = set()
    rest = t
    # 某些汉化标题前面还会多套一层 [汉化组] (C94) [社团 (作者)]，最多剥两层，收集非汉化组标签里的作者/社团
    for _ in range(2):
        m = _LEAD_AUTHOR_RE.match(rest)
        if not m:
            break
        who = m.group(1).strip()
        nxt = m.group(2).strip()
        if not nxt:
            break
        rest = nxt
        if has_chinese_tag(who) and _LEAD_AUTHOR_RE.match(rest):
            continue
        ca = _CIRCLE_AUTHOR_RE.match(who)
        if ca:
            c = _norm_key(ca.group(1))
            if c:
                authors.add(c)
            for part in re.split(r"[、,/&＆]", ca.group(2)):
                p = _norm_key(part)
                if p:
                    authors.add(p)
        else:
            w = _norm_key(who)
            if w:
                authors.add(w)
        break
    core_raw = _BRACKET_TAG_RE.sub(" ", rest).strip()
    core_norm = _norm_key(core_raw)
    nums = _NUM_TOKEN_RE.findall(core_raw)
    seq_marks = tuple(sorted(set(_SEQ_MARK_RE.findall(core_raw))))
    return authors, core_norm, nums, seq_marks


def _same_author(a1: set[str], a2: set[str]) -> bool:
    if not a1 or not a2:
        return False
    if a1 & a2:
        return True
    for x in a1:
        for y in a2:
            if min(len(x), len(y)) >= 3 and (x in y or y in x):
                return True
    return False


def _compute_image_hashes_pil(im) -> list[str]:
    """从已打开的 Pillow Image 计算 64-bit pHash 与 dHash（十六进制字符串 [ph, dh]）。"""
    gray = im.convert("L")
    resample = getattr(Image, "Resampling", Image).BILINEAR
    # 1) dHash (9x8 水平梯度)
    im9 = gray.resize((9, 8), resample)
    px9 = list(im9.getdata())
    dh = 0
    for r in range(8):
        base = r * 9
        for c in range(8):
            dh = (dh << 1) | (1 if px9[base + c + 1] > px9[base + c] else 0)
    # 2) pHash (32x32 2D-DCT 左上 8x8 低频)
    im32 = gray.resize((32, 32), resample)
    px32 = list(im32.getdata())
    # 先对每一行做 8x32 变换，再对每一列做 8x32 变换（总共仅 32*8*32 + 8*8*32 = 10240 次乘加，毫秒级）
    tmp = [
        [sum(_DCT8_32[u][x] * px32[y * 32 + x] for x in range(32)) for u in range(8)]
        for y in range(32)
    ]
    low = [
        sum(_DCT8_32[v][y] * tmp[y][u] for y in range(32))
        for v in range(8)
        for u in range(8)
    ]
    ac = sorted(low[1:])
    med = ac[len(ac) // 2]
    ph = 0
    for val in low:
        ph = (ph << 1) | (1 if val > med else 0)
    return [f"{ph:016x}", f"{dh:016x}"]


def _compute_image_hashes(path: Path) -> list[str] | None:
    """只用 Pillow + 纯 Python 算单张图的 64-bit pHash 与 dHash（十六进制字符串 [ph, dh]）。"""
    if Image is None:
        return None
    try:
        with Image.open(path) as im:
            return _compute_image_hashes_pil(im)
    except Exception:
        return None


def _compute_image_hashes_bytes(data: bytes) -> list[str] | None:
    if Image is None or not data:
        return None
    try:
        with Image.open(BytesIO(data)) as im:
            return _compute_image_hashes_pil(im)
    except Exception:
        return None


def _compute_cbz_cover_hashes(cbz_path: Path) -> list[list[str]]:
    """直接从 cbz 压缩包内前 2 张图计算封面指纹（不需解压，供新传作品按封面匹配同本归位）。"""
    if Image is None or not cbz_path.is_file():
        return []
    out: list[list[str]] = []
    try:
        with zipfile.ZipFile(cbz_path) as z:
            entries = sorted(
                (e for e in z.infolist() if not e.is_dir() and is_image(e.filename)),
                key=lambda e: natural_key(e.filename.replace("\\", "/").rsplit("/", 1)[-1]),
            )[:2]
            for e in entries:
                h = _compute_image_hashes_bytes(z.read(e))
                if h:
                    out.append(h)
    except Exception:
        return []
    return out


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(1 << 20):
            h.update(chunk)
    return h.hexdigest()


def _parse_cached_hashes(raw) -> list[tuple[int, int]]:
    out: list[tuple[int, int]] = []
    if not isinstance(raw, list):
        return out
    for pair in raw:
        if isinstance(pair, (list, tuple)) and len(pair) == 2:
            try:
                out.append((int(pair[0], 16), int(pair[1], 16)))
            except (TypeError, ValueError):
                continue
    return out


def _covers_match(h1: list[tuple[int, int]], h2: list[tuple[int, int]]) -> bool:
    """比对前 2 页封面指纹（含 p1-p1 及 p1-p2/p2-p1 应对汉化组扉页插页），严格阈值防误判。"""
    if not h1 or not h2:
        return False
    for i1, (ph1, dh1) in enumerate(h1):
        for i2, (ph2, dh2) in enumerate(h2):
            if i1 == 1 and i2 == 1:
                continue
            ph = (ph1 ^ ph2).bit_count()
            dh = (dh1 ^ dh2).bit_count()
            if (ph <= 10 and dh <= 12) or (ph <= 8 and dh <= 14) or (dh <= 6 and ph <= 12):
                return True
    return False


def _titles_match(id1: tuple[set[str], str, list[str], tuple[str, ...]], zh1: bool,
                  id2: tuple[set[str], str, list[str], tuple[str, ...]], zh2: bool) -> bool:
    """标题 + 作者兜底匹配：避免拆错不同卷号/总集篇/同作者不同作品。"""
    a1, n1, num1, sm1 = id1
    a2, n2, num2, sm2 = id2
    if not n1 or not n2 or min(len(n1), len(n2)) < 4:
        return False
    if num1 != num2 or sm1 != sm2:
        return False
    sa = _same_author(a1, a2)
    if n1 == n2:
        return sa or len(n1) >= 6
    if sa and (zh1 != zh2):
        short, long = (n1, n2) if len(n1) <= len(n2) else (n2, n1)
        if len(short) >= 4 and long.startswith(short):
            return True
        if len(short) >= 6 and short in long:
            return True
        if SequenceMatcher(None, n1, n2).ratio() >= 0.85:
            return True
    return False


def group_and_sort_items(items: list[dict]) -> list[tuple[dict, int, int]]:
    """按「传输时间倒序 + 同本聚合」排序，返回 [(item, group_size, group_index)]。"""
    by_time = sorted(items, key=lambda it: it.get("received", ""), reverse=True)
    n = len(by_time)
    if n <= 1:
        return [(it, 1, 0) for it in by_time]
    identities = [_parse_work_identity(it.get("title") or it.get("dir") or "") for it in by_time]
    zh_flags = [has_chinese_tag(it.get("title") or it.get("dir") or "") for it in by_time]
    hashes = [_parse_cached_hashes(it.get("cover_hashes")) for it in by_time]
    parent = list(range(n))

    def find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    def union(a: int, b: int) -> None:
        ra, rb = find(a), find(b)
        if ra != rb:
            if ra < rb:
                parent[rb] = ra
            else:
                parent[ra] = rb

    for i in range(n):
        for j in range(i + 1, n):
            if find(i) == find(j):
                continue
            if _covers_match(hashes[i], hashes[j]) or _titles_match(identities[i], zh_flags[i], identities[j], zh_flags[j]):
                union(i, j)

    clusters: dict[int, list[int]] = {}
    for i in range(n):
        clusters.setdefault(find(i), []).append(i)
    # 组间顺序：按组内最新传输时间（即最小下标 i，因 by_time 已按 received 倒序）排列
    # 组内顺序：生肉（无汉化标记）在前，汉化版在后；同类按传输时间倒序
    ordered: list[tuple[dict, int, int]] = []
    for root_idx in sorted(clusters.keys()):
        members = clusters[root_idx]
        if len(members) > 1:
            members.sort(key=lambda idx: (1 if zh_flags[idx] else 0, idx))
        size = len(members)
        for pos, idx in enumerate(members):
            ordered.append((by_time[idx], size, pos))
    return ordered


def is_gid(s: str) -> bool:
    """合法的作品编号：E-Hentai 正数 gid，或绅士漫画/合集拆章的负数 gid。"""
    return bool(GID_RE.fullmatch(s))

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
LOG_DIR.mkdir(exist_ok=True)
_print_lock = threading.Lock()


def log(msg: str) -> None:
    line = f"[{datetime.now():%H:%M:%S}] {msg}"
    with _print_lock:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()
        with (LOG_DIR / f"tablet_{datetime.now():%Y%m%d}.log").open("a", encoding="utf-8") as f:
            f.write(line + "\n")


def emit(ev: str, **data) -> None:
    """给 EXE 界面的结构化事件，一行一个，以 @@ 开头。"""
    line = "@@" + json.dumps({"ev": ev, **data}, ensure_ascii=False, default=str)
    with _print_lock:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()


def natural_key(s: str):
    return [int(t) if t.isdigit() else t for t in re.split(r"(\d+)", s.lower())]


def mtu_dir() -> Path | None:
    try:
        with CONFIG_PATH.open("rb") as f:
            v = tomllib.load(f).get("mtu_dir")
    except (OSError, ValueError):
        v = None
    return Path(v) if v else None


def mtu_python() -> tuple[Path | None, str | None]:
    """manga-translator-ui 的 python.exe，和找不到时的原因。"""
    mtu = mtu_dir()
    if not mtu:
        return None, "没设置 manga-translator-ui 目录（设置页，或 config.toml 的 mtu_dir）"
    # 和 manga-translator-ui 自己的 Win-Start.bat 一样：先用整合包自带的 Python，再用 .venv
    for py in (mtu / "packaging" / "python" / "python.exe", mtu / ".venv" / "Scripts" / "python.exe"):
        if py.exists():
            return py, None
    return None, f"{mtu} 里没有 packaging\\python\\python.exe 或 .venv\\Scripts\\python.exe"


def mtu_device(out_log: Path) -> str | None:
    """从 manga-translator-ui 的输出看出这次用的是 GPU 还是 CPU；还没打印出来时返回 None。"""
    try:
        with out_log.open("rb") as f:
            text = f.read(1 << 20).decode("utf-8", "replace")
    except OSError:
        return None
    if "could not be found in torch" in text:   # 要了 GPU 但 torch 用不了 CUDA，它自己退回 CPU
        return "CPU：manga-translator-ui 的 torch 用不了 CUDA"
    if "使用 GPU: True" in text:
        return "GPU"
    if "使用 GPU: False" in text:
        return "CPU"
    return None


# manga-translator-ui 输出里能看出它在做什么的几行（找最后出现的那一种）
MTU_STAGES = [
    (" -- Downloading:", "正在下载模型"),
    ("初始化翻译器", "正在加载模型"),
    ("Loaded ", "读入译文"),
    ("Running text detection", "找文字"),
    ("Running ocr", "识别文字"),
    ("Running mask refinement", "做蒙版"),
    ("Running inpainting", "去掉原文"),
    ("Inpainting resolution", "去掉原文"),
    ("Running rendering", "嵌入译文"),
    ("JSON saved to", "保存"),
]
MTU_PAGE = re.compile(r"Processing rolling batch \d+/\d+ \(images (\d+)-\d+\)")


def mtu_progress(out_log: Path) -> tuple[int | None, str | None]:
    """从 manga-translator-ui 的输出看出正在处理第几张（这次要处理的里面）、在做哪一步。"""
    try:
        with out_log.open("rb") as f:
            f.seek(0, os.SEEK_END)
            f.seek(max(0, f.tell() - (64 << 10)))
            text = f.read().decode("utf-8", "replace")
    except OSError:
        return None, None
    pages = MTU_PAGE.findall(text)
    best = max(((text.rfind(k), v) for k, v in MTU_STAGES), default=(-1, None))
    return (int(pages[-1]) if pages else None), (best[1] if best[0] >= 0 else None)


def kill_tree(proc: subprocess.Popen) -> None:
    """结束 manga-translator-ui 和它可能开的子进程。"""
    if os.name == "nt":
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(proc.pid)], capture_output=True,
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    else:
        proc.kill()
    try:
        proc.wait(timeout=10)
    except subprocess.TimeoutExpired:
        proc.kill()


class Stopped(Exception):
    """在界面上点了「停止」。"""

    def __init__(self, done: int, total: int):
        super().__init__("已停止")
        self.done, self.total = done, total


def elapsed(start: float) -> str:
    s = int(time.time() - start)
    return f"{s // 3600}:{s // 60 % 60:02d}:{s % 60:02d}" if s >= 3600 else f"{s // 60}:{s % 60:02d}"


def is_image(name: str) -> bool:
    n = name.replace("\\", "/").rsplit("/", 1)[-1]
    return Path(n).suffix.lower() in IMAGE_EXTS and not TMP_CROP.match(n) and not n.startswith(".")


def human_size(n: int) -> str:
    for unit in ("B", "KB", "MB", "GB"):
        if n < 1024 or unit == "GB":
            return f"{n:.0f} {unit}" if unit == "B" else f"{n:.1f} {unit}"
        n /= 1024
    return f"{n:.1f} GB"


def safe_name(name: str) -> str:
    """Windows 文件名里不能有的字符换成下划线，去掉结尾的点和空格，太长的截短。"""
    name = BAD_CHARS.sub("_", name).strip().rstrip(". ")
    return name[:150].rstrip(". ") or "_"


def is_locked_error(e: OSError) -> bool:
    """文件被别的程序占着（安全软件刚收完就在扫描、索引服务在读）：Windows 报 32 / 33 / 5 号错误。"""
    return isinstance(e, PermissionError) or getattr(e, "winerror", None) in (5, 32, 33)


def retry_locked(fn, timeout: float = 20.0, on_wait=None):
    """执行 fn()；文件被占用时每 0.5 秒重试，最多等 timeout 秒，等待中每秒调用一次 on_wait(已等秒数)。"""
    start = time.monotonic()
    shown = 0
    while True:
        try:
            return fn()
        except OSError as e:
            waited = time.monotonic() - start
            if not is_locked_error(e) or waited >= timeout:
                raise
            if on_wait and int(waited) > shown:
                shown = int(waited)
                on_wait(shown)
            time.sleep(0.5)


def move_into_place(part: Path, target: Path, on_wait=None) -> None:
    """把收完的 .part 换成正式文件。大文件刚写完常被安全软件（如火绒）拿去扫描，这期间不能改名：
    先等一会儿，还不行就复制一份（扫描时通常允许读），剩下的 .part 稍后再删。"""
    try:
        retry_locked(lambda: os.replace(part, target), timeout=20.0, on_wait=on_wait)
        return
    except OSError as e:
        if not is_locked_error(e):
            raise
    tmp = target.with_name(target.name + ".copy")
    shutil.copyfile(part, tmp)
    retry_locked(lambda: os.replace(tmp, target), timeout=10.0)
    try:
        part.unlink()
    except OSError:
        # 还被占着：留着也没关系，下次同一本发来会直接覆盖；稍后在后台再试着删
        threading.Thread(target=lambda: retry_locked(lambda: part.unlink(missing_ok=True), timeout=300.0),
                         daemon=True).start()


# ---------------------------------------------------------------- 状态

class State:
    """tablet_state.json：配对过的平板（令牌）和收到的作品。只有这个进程写它。"""

    def __init__(self, path: Path):
        self.path = path
        self.lock = threading.RLock()
        try:
            self.data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            self.data = {}
        self.data.setdefault("server_id", secrets.token_hex(8))
        self.data.setdefault("tokens", {})
        self.data.setdefault("items", {})
        self.save()

    def save(self) -> None:
        with self.lock:
            tmp = self.path.with_suffix(".tmp")
            tmp.write_text(json.dumps(self.data, ensure_ascii=False, indent=1), encoding="utf-8")
            os.replace(tmp, self.path)

    @property
    def items(self) -> dict:
        return self.data["items"]

    def item(self, gid: str) -> dict | None:
        return self.items.get(str(gid))

    def update(self, gid: str, save: bool = True, **kv) -> dict:
        """save=False 只改内存（接收进度这种一秒变几次的），下一次 save 时一起写进文件。"""
        with self.lock:
            it = self.items.setdefault(str(gid), {"gid": int(gid)})
            it.update(kv, updated=datetime.now().isoformat(timespec="seconds"))
            if save:
                self.save()
            return it


# ---------------------------------------------------------------- 作品

class Bridge:
    def __init__(self, root: Path, port: int, ocr: bool):
        self.root = root
        self.port = port
        self.ocr = ocr
        self.state = State(STATE_PATH)
        self.code = ""
        self.bad_codes = 0
        self.jobs: Queue = Queue()           # 识别原文、渲染、打包（很慢，一本一本来）
        self.extract_jobs: Queue = Queue()   # 解压单独一条队列，不用排在几十分钟的识别原文后面
        self.unpack_lock = threading.Lock()  # 解压线程和识别原文前的补解压不能同时写同一个文件夹
        self.running: str | None = None   # 正在跑 manga-translator-ui 的那本
        self.stop_requested: set[str] = set()
        self.seen: dict[str, float] = {}   # 平板令牌 -> 最近一次请求的时间
        self.new_code()

    # ---- 路径 ----

    def paths(self, it: dict) -> tuple[Path, Path, Path]:
        """(作品文件夹, cbz, 解压出的工作文件夹)。"""
        folder = self.root / it["folder"] / it["dir"]
        gid = str(it["gid"])
        return folder, folder / f"{gid}.cbz", self.root / it["folder"] / gid

    def original(self, it: dict) -> Path:
        """第一次打包前留一份平板发来的原版，之后每次打包都从它重来，打包几次结果都一样。"""
        folder, _, _ = self.paths(it)
        return folder / f"{it['gid']}.original.cbz"

    def result_images(self, it: dict) -> list[Path]:
        _, _, work = self.paths(it)
        res = work / "manga_translator_work" / "result"
        if not res.is_dir():
            return []
        return sorted((p for p in res.iterdir() if p.is_file() and is_image(p.name)), key=lambda p: natural_key(p.name))

    def view(self, it: dict, group_id: str | None = None, group_size: int = 1, group_index: int = 0) -> dict:
        """给平板和界面看的一条：状态加上当前译图数量。"""
        out = {k: it.get(k) for k in ("gid", "title", "folder", "dir", "state", "message", "pages", "translated", "device", "received", "updated")}
        if it.get("state") in ("waiting", "error", "ready", "taken", "stopped"):
            out["translated_now"] = len(self.result_images(it))
        # 送回平板几次（第几版）；记次数之前就取回过的旧记录算 1 次
        out["taken_count"] = int(it.get("taken_count") or (1 if it.get("state") == "taken" else 0))
        if group_size > 1:
            out["group_id"] = group_id or str(it.get("gid"))
            out["group_size"] = group_size
            out["group_index"] = group_index
        else:
            out["group_id"] = ""
            out["group_size"] = 1
            out["group_index"] = 0
        return out

    def keep_taken_count(self, gid: str) -> None:
        """重新打包、渲染、识别或平板重发前：以前取回过但还没记次数的旧记录先记成 1 次，状态变了也不丢，下次取回就是第 2 版。"""
        it = self.state.item(gid)
        if it and it.get("state") == "taken" and not it.get("taken_count"):
            self.state.update(gid, save=False, taken_count=1)

    def hidden_view(self, it: dict) -> dict:
        """已移出记录里的一条：附带接收时间以及原图文件夹、cbz 是否还在磁盘上。"""
        out = self.view(it)
        out["received"] = it.get("received")
        if it.get("folder") and it.get("dir"):
            _, cbz, work = self.paths(it)
            out["has_work"] = work.is_dir()
            out["has_cbz"] = cbz.is_file()
        else:
            out["has_work"] = False
            out["has_cbz"] = False
        return out

    def folders(self) -> dict:
        today = datetime.now().strftime("%Y-%m-%d")
        rows = []
        if self.root.is_dir():
            for d in self.root.iterdir():
                if not d.is_dir() or d.name.startswith((".", "_")) or d.name in SKIP_DIRS or is_gid(d.name):
                    continue
                works = [w for w in d.iterdir() if w.is_dir() and WORK_DIR_RE.match(w.name)]
                untranslated = 0
                for w in works:
                    gid_part = WORK_DIR_RE.match(w.name).group(1)
                    res = d / gid_part / "manga_translator_work" / "result"
                    if not res.is_dir() or not any(res.iterdir()):
                        untranslated += 1
                rows.append({"name": d.name, "count": len(works), "untranslated": untranslated,
                             "mtime": int(d.stat().st_mtime)})
        rows.sort(key=lambda r: natural_key(r["name"]), reverse=True)
        return {"folders": rows, "suggest": today, "root": str(self.root)}

    def _batch_dirs_for_locate(self) -> list[Path]:
        """返回可用于自动归位查找的批次目录列表：日期目录优先（新到旧），跳过辅助/归档目录。"""
        if not self.root.is_dir():
            return []
        dated, others = [], []
        for d in self.root.iterdir():
            if (not d.is_dir() or d.name.startswith((".", "_"))
                    or d.name in SKIP_DIRS or d.name in NON_BATCH_LOCATE_DIRS or is_gid(d.name)):
                continue
            if DATE_FOLDER_RE.match(d.name):
                dated.append(d)
            else:
                others.append(d)
        dated.sort(key=lambda d: natural_key(d.name), reverse=True)
        others.sort(key=lambda d: natural_key(d.name), reverse=True)
        return dated + others

    def _find_gid_dir_in_batch(self, batch_dir: Path, gid: str) -> tuple[bool, str | None]:
        """检查某批次目录下是否存在该 gid 的工作文件夹或作品文件夹，返回 (是否存在, 已有作品文件夹名)。"""
        if not batch_dir.is_dir():
            return False, None
        has_work = (batch_dir / gid).is_dir()
        found_dir: str | None = None
        prefix = f"{gid}-"
        try:
            for sub in batch_dir.iterdir():
                if sub.is_dir() and sub.name.startswith(prefix):
                    found_dir = sub.name
                    break
        except OSError:
            pass
        return (has_work or found_dir is not None), found_dir

    def locate_existing(
        self,
        gid: str,
        title: str = "",
        dirname: str = "",
        cover_hashes: list[list[str]] | None = None,
    ) -> dict | None:
        """查找该 gid（或同本不同 gid 的生肉/汉化姐妹本）在电脑上已存在的批次文件夹。
        返回 {"folder", "dir", "match": "gid"|"same_work", "matched_gid", "matched_title", "source"} 或 None。
        """
        gid_s = str(gid)
        # 1) 同 gid：优先查 tablet_state.json 且验证磁盘仍存在该作品
        it = self.state.item(gid_s)
        if it and it.get("folder"):
            old_folder = str(it["folder"])
            if old_folder not in SKIP_DIRS and old_folder not in NON_BATCH_LOCATE_DIRS:
                batch_dir = self.root / old_folder
                old_dir = str(it.get("dir") or "")
                exists_exact = bool(old_dir and (batch_dir / old_dir).is_dir())
                exists_any, disk_dir = self._find_gid_dir_in_batch(batch_dir, gid_s)
                if exists_exact or exists_any:
                    return {
                        "folder": old_folder,
                        "dir": old_dir if exists_exact else disk_dir,
                        "match": "gid",
                        "matched_gid": int(gid_s),
                        "matched_title": it.get("title") or old_dir or gid_s,
                        "source": "state",
                    }

        # 2) 同 gid：扫描磁盘上的批次目录（覆盖已彻底清除记录或在外部放进来的作品）
        for batch_dir in self._batch_dirs_for_locate():
            exists_any, disk_dir = self._find_gid_dir_in_batch(batch_dir, gid_s)
            if exists_any:
                return {
                    "folder": batch_dir.name,
                    "dir": disk_dir,
                    "match": "gid",
                    "matched_gid": int(gid_s),
                    "matched_title": (disk_dir[len(gid_s) + 1:] if disk_dir and disk_dir.startswith(f"{gid_s}-") else gid_s),
                    "source": "disk",
                }

        # 3) 同本不同 gid（生肉 <-> 汉化版）：先比对封面指纹，再比对规范化标题+作者
        req_text = title or (dirname[len(gid_s) + 1:] if dirname.startswith(f"{gid_s}-") else dirname)
        req_id = _parse_work_identity(req_text) if req_text else (set(), "", [], ())
        req_zh = has_chinese_tag(req_text) if req_text else False
        req_hashes = _parse_cached_hashes(cover_hashes) if cover_hashes else []
        if not req_hashes and not req_id[1]:
            return None

        candidates: list[tuple[tuple, dict]] = []
        with self.state.lock:
            all_items = list(self.state.items.values())
        for other in all_items:
            ogid = str(other.get("gid", ""))
            if not ogid or ogid == gid_s:
                continue
            ofolder = str(other.get("folder") or "")
            if (not ofolder or ofolder in SKIP_DIRS or ofolder in NON_BATCH_LOCATE_DIRS
                    or ofolder.startswith((".", "_"))):
                continue
            batch_dir = self.root / ofolder
            odir = str(other.get("dir") or "")
            if not ((batch_dir / ogid).is_dir() or (odir and (batch_dir / odir).is_dir())):
                continue
            other_text = other.get("title") or odir or ""
            other_hashes = _parse_cached_hashes(other.get("cover_hashes"))
            by_cover = bool(req_hashes and other_hashes and _covers_match(req_hashes, other_hashes))
            by_title = False
            if not by_cover and req_id[1] and other_text:
                other_id = _parse_work_identity(other_text)
                other_zh = has_chinese_tag(other_text)
                by_title = _titles_match(req_id, req_zh, other_id, other_zh)
            if not (by_cover or by_title):
                continue
            other_is_zh = has_chinese_tag(other_text)
            # 排序优先级（越大越优先）：未移出 > 封面命中 > 生肉优先 > 最近接收
            score = (
                0 if other.get("hidden") else 1,
                1 if by_cover else 0,
                0 if other_is_zh else 1,
                other.get("received") or "",
            )
            candidates.append((score, {
                "folder": ofolder,
                "dir": None,   # 同本不同 gid 保留各自独立的 {gid}-... 目录
                "match": "same_work",
                "matched_gid": int(ogid),
                "matched_title": other.get("title") or odir or ogid,
                "source": "state",
            }))
        if not candidates:
            return None
        candidates.sort(key=lambda x: x[0], reverse=True)
        return candidates[0][1]

    # ---- 任务 ----

    # 每种任务排队、运行时的状态；从队列取出时状态已经不是这些（比如排队时点了停止）就不做
    JOB_STATES = {"extract": ("extract_queued", "extracting"), "ocr": ("ocr_queued", "ocr"),
                  "pack": ("pack_queued", "packing"), "render": ("render_queued", "rendering")}
    RESUME_BUTTON = {"ocr": ("识别原文", "重新识别原文"), "render": ("渲染", "渲染并送回")}

    def worker(self, jobs: Queue | None = None) -> None:
        jobs = jobs or self.jobs
        while True:
            kind, gid = jobs.get()
            it = self.state.item(gid)
            if not it or it.get("state") not in self.JOB_STATES[kind]:
                continue
            if kind != "extract":   # 解压在另一条线程，别清掉同一本识别原文的停止请求
                self.stop_requested.discard(gid)
            try:
                if kind == "extract":
                    self.extract(it)
                elif kind == "ocr":
                    self.run_ocr(it)
                elif kind == "pack":
                    self.pack(it)
                elif kind == "render":
                    self.render(it)
            except Stopped as e:
                what, button = self.RESUME_BUTTON[kind]
                log(f"{gid} {what}已停止：{e.done}/{e.total} 页")
                self.state.update(gid, state="stopped",
                                  message=f"已停止{what}：完成 {e.done}/{e.total} 页，再点「{button}」从没做完的页接着做")
            except Exception as e:   # 一本出错不影响其他的
                log(f"{gid} {kind} 出错：{e!r}")
                what = {"extract": "解压", "ocr": "识别原文", "pack": "打包", "render": "渲染"}[kind]
                self.state.update(gid, state="error", message=f"{what}失败：{e}")
            self.changed()

    def hidden_count(self) -> int:
        return sum(1 for it in self.state.items.values() if it.get("hidden"))

    def changed(self) -> None:
        emit("tablet_items", items=self.sorted_views(), hidden_count=self.hidden_count())

    def sorted_items(self) -> list[dict]:
        items = [it for it in self.state.items.values() if not it.get("hidden")]
        return sorted(items, key=lambda it: it.get("received", ""), reverse=True)

    def sorted_views(self) -> list[dict]:
        """返回按「传输时间倒序 + 同本聚合」排好的列表视图（每条带 group_id / group_size / group_index / received）。"""
        items = [it for it in self.state.items.values() if not it.get("hidden")]
        grouped = group_and_sort_items(items)
        out: list[dict] = []
        cur_group_id = ""
        for it, gsize, gidx in grouped:
            if gsize > 1:
                if gidx == 0:
                    cur_group_id = str(it.get("gid"))
                out.append(self.view(it, group_id=cur_group_id, group_size=gsize, group_index=gidx))
            else:
                out.append(self.view(it))
        return out

    def compute_cover_hashes(self, it: dict) -> list[list[str]]:
        """读取解压目录前 2 张图计算封面感知哈希（应对汉化组插扉页），无原图返回空列表。"""
        if not it.get("folder") or not it.get("dir"):
            return []
        _, _, work = self.paths(it)
        if not work.is_dir():
            return []
        try:
            imgs = sorted(
                (p for p in work.iterdir() if p.is_file() and is_image(p.name)),
                key=lambda p: natural_key(p.name),
            )[:2]
        except OSError:
            return []
        out: list[list[str]] = []
        for p in imgs:
            h = _compute_image_hashes(p)
            if h:
                out.append(h)
        return out

    def update_cover_hashes(self, gid: str, save: bool = True) -> bool:
        it = self.state.item(gid)
        if not it:
            return False
        hs = self.compute_cover_hashes(it)
        if not hs:
            return False
        self.state.update(gid, save=save, cover_hashes=hs, cover_hash_ver=_COVER_HASH_VER)
        return True

    def backfill_cover_hashes(self) -> None:
        """后台为在列且缺少封面指纹的作品补算哈希并持久化，算完后自动推送最新聚合顺序。"""
        if Image is None:
            return
        with self.state.lock:
            targets = [
                str(it["gid"]) for it in self.state.items.values()
                if not it.get("hidden")
                and it.get("state") not in ("receiving", "extract_queued", "extracting")
                and (it.get("cover_hash_ver") != _COVER_HASH_VER or not it.get("cover_hashes"))
            ]
        if not targets:
            return
        filled = 0
        for gid in targets:
            if self.update_cover_hashes(gid, save=False):
                filled += 1
        if filled:
            self.state.save()
            log(f"已为 {filled} 本作品补算封面指纹，刷新同本聚合顺序")
            self.changed()

    def hidden_items(self) -> list[dict]:
        items = [it for it in self.state.items.values() if it.get("hidden")]
        return sorted(items, key=lambda it: it.get("updated") or it.get("received") or "", reverse=True)

    def extract(self, it: dict) -> None:
        gid = str(it["gid"])
        _, _, work = self.paths(it)
        self.state.update(gid, state="extracting", message="正在解压")
        self.changed()
        with self.unpack_lock:
            stats = self.unpack(it)
        n = stats["pages"]
        is_reupload = (stats["unchanged"] > 0 or stats["changed"] > 0 or stats["removed"] > 0)
        diff_parts = []
        if stats["changed"]:
            diff_parts.append(f"更新 {stats['changed']} 页")
        if stats["added"]:
            diff_parts.append(f"新增 {stats['added']} 页")
        if stats["removed"]:
            diff_parts.append(f"清理删减 {stats['removed']} 页")
        if stats["unchanged"]:
            diff_parts.append(f"未变 {stats['unchanged']} 页")
        diff_text = "，".join(diff_parts)
        if is_reupload:
            log(f"{gid} 增量解压 {n} 张（{diff_text}，清理旧产物 {stats['invalidated_files']} 个）→ {work}")
        else:
            log(f"{gid} 解压 {n} 张 → {work}")
        hs = self.compute_cover_hashes(it)
        extra = {"pages": n}
        if hs:
            extra["cover_hashes"] = hs
            extra["cover_hash_ver"] = _COVER_HASH_VER
        self.state.update(gid, **extra)
        if (self.state.item(gid) or {}).get("state") != "extracting":
            return   # 解压期间在界面上点了识别原文等：那个任务会接着做，不要把状态改回去
        py, problem = mtu_python()
        if self.ocr and py:
            if has_chinese_tag(it.get("title") or it.get("dir") or ""):
                log(f"{gid} 标题含汉化/中文标记，跳过自动识别原文")
                self.state.update(gid, state="waiting", message="标题含汉化/中文标记，已跳过自动识别原文", partial=None)
                emit("tablet_notice", text=f"收到 {it.get('title') or gid}，已解压到 {it['folder']}\\{gid}（已含汉化/中文标记，跳过自动识别）")
            else:
                ocr_done, total_pages = self._ocr_coverage(work, clean_dangling=True)
                need = max(0, total_pages - ocr_done)
                if total_pages > 0 and need == 0:
                    if stats["removed"]:
                        msg = f"已清理删减的 {stats['removed']} 页，其余 {total_pages} 页已有识图，已跳过重复识图"
                    else:
                        msg = f"原图无变化且已有识图（共 {total_pages} 页），已跳过重复识图"
                    log(f"{gid} {msg}")
                    self.state.update(gid, state="waiting", message=msg, partial=None, ocr_reuse=None, ocr_need=None)
                    emit("tablet_notice", text=f"{it.get('title') or gid}：{msg}")
                elif ocr_done > 0:
                    msg = f"已增量解压（需识图 {need} 页，复用 {ocr_done} 页），等待识别原文"
                    self.state.update(gid, state="ocr_queued", message=msg, partial="ocr", ocr_reuse=ocr_done, ocr_need=need)
                    self.jobs.put(("ocr", gid))
                else:
                    self.state.update(gid, state="ocr_queued", message="已解压，等待识别原文", partial=None, ocr_reuse=None, ocr_need=None)
                    self.jobs.put(("ocr", gid))
        else:
            # 打开了自动识别却跑不了：写明原因，不能只说「等你翻译」
            wait_msg = "等你翻译" if not self.ocr else f"没有自动识别原文：{problem}"
            if is_reupload and not self.ocr:
                wait_msg = f"已更新（{diff_text}），等你翻译"
            self.state.update(gid, state="waiting", message=wait_msg, partial=None, ocr_reuse=None, ocr_need=None)
            emit("tablet_notice", text=f"收到 {it.get('title') or gid}，已解压到 {it['folder']}\\{gid}"
                 + ("" if not self.ocr else f"（没有自动识别原文：{problem}）"))

    def has_pages(self, it: dict) -> bool:
        _, _, work = self.paths(it)
        return work.is_dir() and any(p.is_file() and is_image(p.name) for p in work.iterdir())

    def count_pages(self, it: dict) -> int:
        """解压出的原图有几张（没有工作文件夹时是 0）。"""
        _, _, work = self.paths(it)
        if not work.is_dir():
            return 0
        return sum(1 for p in work.iterdir() if p.is_file() and is_image(p.name))

    def backfill_pages(self) -> int:
        """启动时：在别处解压好、没经过这里解压的记录没有页数，按工作文件夹里的原图张数补上。返回补了几条。"""
        filled = 0
        with self.state.lock:
            for it in self.state.items.values():
                if it.get("pages") or it.get("state") in ("receiving", "extract_queued", "extracting", "error"):
                    continue
                if not it.get("folder") or not it.get("dir"):
                    continue
                n = self.count_pages(it)
                if n:
                    it["pages"] = n
                    filled += 1
            if filled:
                self.state.save()
        return filled

    def ensure_extracted(self, it: dict) -> None:
        """识别原文前确认原图已经解压：还在排队等解压时就点了「识别原文」，解压任务会被跳过，这里补上。"""
        gid = str(it["gid"])
        with self.unpack_lock:   # 解压线程正在解这一本时等它解完
            if self.has_pages(it):
                # 在别处解压好的（不是这里解的）没有记页数：列表里会不显示页数，顺手补上
                if not (self.state.item(gid) or {}).get("pages"):
                    self.state.update(gid, pages=self.count_pages(it))
                return
            _, cbz, work = self.paths(it)
            if not cbz.is_file():
                raise RuntimeError(f"还没解压，也找不到 {cbz}，请在平板上重新发送")
            log(f"{gid} 还没解压，先解压再继续")
            n = self.unpack(it)["pages"]
        log(f"{gid} 解压 {n} 张 → {work}")
        hs = self.compute_cover_hashes(it)
        extra = {"pages": n}
        if hs:
            extra["cover_hashes"] = hs
            extra["cover_hash_ver"] = _COVER_HASH_VER
        self.state.update(gid, **extra)

    @staticmethod
    def _invalidate_stems(work: Path, stems: set[str]) -> int:
        """删除变动/新增/删减页在 manga_translator_work 下对应的旧识别、原文、译文与渲染产物。"""
        if not stems:
            return 0
        mtw = work / "manga_translator_work"
        if not mtw.is_dir():
            return 0
        removed = 0
        targets: list[Path] = []
        jdir = mtw / "json"
        if jdir.is_dir():
            want_json = {f"{s}_translations.json" for s in stems}
            for p in jdir.iterdir():
                if p.is_file() and p.name.lower() in want_json:
                    targets.append(p)
        odir = mtw / "originals"
        if odir.is_dir():
            want_orig = {f"{s}_original" for s in stems}
            for p in odir.iterdir():
                if p.is_file() and p.stem.lower() in want_orig:
                    targets.append(p)
        tdir = mtw / "translations"
        if tdir.is_dir():
            want_tr = {f"{s}_translated" for s in stems}
            for p in tdir.iterdir():
                if p.is_file() and p.stem.lower() in want_tr:
                    targets.append(p)
        rdir = mtw / "result"
        if rdir.is_dir():
            for p in rdir.iterdir():
                if p.is_file() and is_image(p.name) and p.stem.lower() in stems:
                    targets.append(p)
        idir = mtw / "inpainted"
        if idir.is_dir():
            want_inp = stems | {f"{s}_inpainted" for s in stems}
            for p in idir.iterdir():
                if p.is_file() and is_image(p.name) and p.stem.lower() in want_inp:
                    targets.append(p)
        ydir = mtw / "yolo_labels"
        if ydir.is_dir():
            for p in ydir.iterdir():
                if p.is_file() and p.stem.lower() in stems:
                    targets.append(p)
        tmp_render = mtw / "_tablet_render"
        if tmp_render.is_dir():
            for p in tmp_render.rglob("*"):
                if p.is_file() and is_image(p.name) and p.stem.lower() in stems:
                    targets.append(p)
        for p in targets:
            try:
                retry_locked(lambda p=p: p.unlink(missing_ok=True), timeout=5.0)
                removed += 1
            except OSError as e:
                log(f"清理旧产物失败 {p}：{e}")
        return removed

    @staticmethod
    def _ocr_coverage(work: Path, clean_dangling: bool = False) -> tuple[int, int]:
        """统计当前原图中有多少页已同时具备 originals/*_original.* 与 json/*_translations.json。
        clean_dangling=True 时清理有 originals 却缺 json 的半截记录，避免 MTU 误跳过。
        """
        if not work.is_dir():
            return 0, 0
        page_stems = {p.stem.lower() for p in work.iterdir() if p.is_file() and is_image(p.name)}
        if not page_stems:
            return 0, 0
        mtw = work / "manga_translator_work"
        jdir = mtw / "json"
        odir = mtw / "originals"
        json_stems: set[str] = set()
        if jdir.is_dir():
            for p in jdir.iterdir():
                low = p.name.lower()
                if p.is_file() and low.endswith("_translations.json"):
                    json_stems.add(low[:-len("_translations.json")])
        orig_by_stem: dict[str, list[Path]] = {}
        if odir.is_dir():
            for p in odir.iterdir():
                low_stem = p.stem.lower()
                if p.is_file() and low_stem.endswith("_original"):
                    orig_by_stem.setdefault(low_stem[:-len("_original")], []).append(p)
        done = 0
        for s in page_stems:
            has_j = s in json_stems
            has_o = s in orig_by_stem
            if has_j and has_o:
                done += 1
            elif has_o and not has_j and clean_dangling:
                for p in orig_by_stem[s]:
                    try:
                        p.unlink(missing_ok=True)
                    except OSError:
                        pass
        return done, len(page_stems)

    def unpack(self, it: dict) -> dict:
        """按页比对把 cbz 里的图片同步解压到工作文件夹：
        - 内容与文件名完全未变的页：跳过重写，完整保留 manga_translator_work 里的识别/译文/译图；
        - 内容变化、换扩展名或新增的页：覆盖写入，并清除该页旧识别/译图产物以便增量重识；
        - 新 cbz 里已删减的旧页：从工作文件夹根目录删除旧原图，并清理其孤儿产物。
        调用方持有 unpack_lock。"""
        gid = str(it["gid"])
        _, cbz, work = self.paths(it)
        work.mkdir(parents=True, exist_ok=True)
        old_images: dict[str, list[Path]] = {}
        for p in work.iterdir():
            if p.is_file() and is_image(p.name):
                old_images.setdefault(p.stem.lower(), []).append(p)
        n = 0
        unchanged = 0
        changed = 0
        added = 0
        removed = 0
        new_stems: set[str] = set()
        dirty_stems: set[str] = set()
        shown = time.monotonic()
        with zipfile.ZipFile(cbz) as z:
            entries = [e for e in z.infolist() if not e.is_dir() and is_image(e.filename)]
            for e in entries:
                name = safe_name(e.filename.replace("\\", "/").rsplit("/", 1)[-1])
                stem = Path(name).stem.lower()
                raw = z.read(e)
                existing = old_images.get(stem, [])
                same = False
                if len(existing) == 1 and existing[0].name == name:
                    try:
                        if existing[0].stat().st_size == len(raw):
                            same = (_sha256_file(existing[0]) == hashlib.sha256(raw).hexdigest())
                    except OSError:
                        same = False
                if same:
                    unchanged += 1
                else:
                    for old_p in existing:
                        if old_p.name != name:
                            try:
                                retry_locked(lambda p=old_p: p.unlink(missing_ok=True), timeout=5.0)
                            except OSError as err:
                                log(f"{gid} 清理旧原图失败 {old_p.name}：{err}")
                    (work / name).write_bytes(raw)
                    if existing:
                        changed += 1
                    else:
                        added += 1
                    dirty_stems.add(stem)
                new_stems.add(stem)
                n += 1
                if time.monotonic() - shown >= 0.5:
                    shown = time.monotonic()
                    self.state.update(gid, save=False, message=f"正在解压 {n}/{len(entries)} 页")
                    self.changed()
        for stem, paths in old_images.items():
            if stem not in new_stems:
                for old_p in paths:
                    try:
                        retry_locked(lambda p=old_p: p.unlink(missing_ok=True), timeout=5.0)
                    except OSError as err:
                        log(f"{gid} 清理已删减旧原图失败 {old_p.name}：{err}")
                removed += 1
                dirty_stems.add(stem)
        inv = self._invalidate_stems(work, dirty_stems)
        return {"pages": n, "unchanged": unchanged, "changed": changed, "added": added,
                "removed": removed, "invalidated_files": inv}

    def run_mtu(self, gid: str, work: Path, cli: dict, conf_name: str, extra: list[str] = (), no_translator: bool = False,
                label: str = "", done=None) -> str | None:
        """跑一遍 manga-translator-ui 的命令行（local 模式），cli 是这次要用的工作流开关，其他设置照它自己的 config.json。
        done() 数出已经做完几页（包括以前做好、这次跳过的），跑的时候每两秒更新一次状态
        （「label 12/30 页 · 第 13 页去掉原文 · GPU」）。返回这次用的是 GPU 还是 CPU。点了停止时抛出 Stopped。
        每次都是单独的进程，跑完进程退出，模型占的内存和显存随之释放。"""
        py, problem = mtu_python()
        if not py:
            raise RuntimeError(problem)
        mtu = mtu_dir()
        conf = json.loads((mtu / "config" / "config.json").read_text(encoding="utf-8"))
        flags = dict(template=False, save_text=False, load_text=False, translate_json_only=False,
                     generate_and_export=False, replace_translation=False, export_from_local_json=False)
        flags.update(cli)
        conf.setdefault("cli", {}).update(flags)
        if no_translator:
            conf.setdefault("translator", {})["translator"] = "none"
        CACHE_DIR.mkdir(exist_ok=True)
        conf_file = CACHE_DIR / conf_name
        conf_file.write_text(json.dumps(conf, ensure_ascii=False), encoding="utf-8")
        total = len([p for p in work.iterdir() if p.is_file() and is_image(p.name)])
        out_log = LOG_DIR / f"mtu_{Path(conf_name).stem}_{gid}.log"   # 输出写文件，不用管道，免得输出太多卡住
        with out_log.open("wb") as f:
            # --use-gpu：不管 config.json 里开没开都用 GPU；torch 用不了 CUDA 时它自己退回 CPU（mtu_device 会看出来）
            proc = subprocess.Popen([str(py), "-X", "utf8", "-m", "manga_translator", "local", "-i", str(work), "--config", str(conf_file),
                                     "--use-gpu", *extra],
                                    cwd=mtu, env=dict(os.environ, PYTHONUTF8="1"), stdout=f, stderr=subprocess.STDOUT,
                                    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            self.running = gid
            try:
                started = time.time()
                end = started + 6 * 3600
                last = None
                device = None
                first = done() if done else 0   # 以前做好的页，这次会跳过
                while True:
                    try:
                        code = proc.wait(timeout=2)
                        break
                    except subprocess.TimeoutExpired:
                        pass
                    if gid in self.stop_requested:
                        kill_tree(proc)
                        n = done() if done else 0
                        raise Stopped(min(n, total) if total else n, total)
                    if time.time() > end:
                        kill_tree(proc)
                        raise RuntimeError("manga-translator-ui 跑了 6 个小时还没完，已停止")
                    if not device or device == "GPU":   # 退回 CPU 的警告在「使用 GPU: True」之后才打印
                        device = mtu_device(out_log) or device
                    if label:
                        # 每两秒一次：做完几页、正在做第几页的哪一步、已用时间
                        n = (min(done(), total) if total else done()) if done else None
                        pages = "" if n is None else (f" {n}/{total} 页" if total else f" {n} 页")
                        page, stage = mtu_progress(out_log)
                        if page is not None:   # 它的编号只算这次要做的页，前面跳过的页加回去
                            now = f" · 第 {min(first + page, total) if total else first + page} 页{stage or ''}"
                        else:
                            now = f" · {stage or '正在启动'}"
                        msg = f"{label}{pages}{now}{f' · {device}' if device else ''} · 已用 {elapsed(started)}"
                        if msg != last:
                            last = msg
                            self.state.update(gid, save=False, message=msg)
                            self.changed()
            finally:
                self.running = None
        if gid in self.stop_requested:   # 刚好在点停止时结束
            n = done() if done else 0
            raise Stopped(min(n, total) if total else n, total)
        if code != 0:
            tail = out_log.read_bytes().decode("utf-8", "replace").strip().splitlines()[-3:]
            raise RuntimeError(f"manga-translator-ui 退出码 {code}：{' / '.join(tail)}")
        return mtu_device(out_log) or device

    def run_ocr(self, it: dict) -> None:
        """用 manga-translator-ui 的「导出原文」模式识别整本（不翻译、不渲染），结果在 manga_translator_work 里。"""
        gid = str(it["gid"])
        _, _, work = self.paths(it)
        self.ensure_extracted(it)
        # 上次停止/被打断或增量更新时接着识别（已经有原文的页跳过），否则全部重新识别
        resume = it.get("partial") == "ocr"
        reused_before = 0
        need_before = 0
        if resume:
            reused_before, total_now = self._ocr_coverage(work, clean_dangling=True)
            need_before = max(0, total_now - reused_before)
            if total_now > 0 and need_before == 0:
                msg = f"全部 {total_now} 页已有原文识别，已跳过重复识图"
                log(f"{gid} {msg}")
                self.state.update(gid, state="waiting", message=msg, partial=None, ocr_reuse=None, ocr_need=None)
                return
        is_incremental = resume and bool(it.get("ocr_reuse"))
        start_msg = (f"正在增量识别原文（需识图 {need_before} 页，复用 {reused_before} 页）"
                     if is_incremental else ("正在接着识别原文" if resume else "正在识别原文"))
        self.state.update(gid, state="ocr", message=start_msg, partial="ocr")
        self.changed()
        mode_lbl = f"增量（需 {need_before} 页，复用 {reused_before} 页）" if is_incremental else ("接着" if resume else "")
        log(f"{gid} 用 manga-translator-ui {mode_lbl}识别原文：{work}")
        t = time.time()
        jdir = work / "manga_translator_work" / "json"
        start = 0 if resume else time.time() - 1
        # 识别好一页就写一份 json（重新识别时旧的也在，只数这次写的；接着识别时以前的也算）
        done = lambda: sum(1 for p in jdir.glob("*_translations.json") if p.stat().st_mtime >= start) if jdir.is_dir() else 0
        device = self.run_mtu(gid, work, dict(template=True, save_text=True, save_to_source_dir=True, overwrite=not resume),
                              "tablet_ocr.json", no_translator=True, label="正在识别原文", done=done)
        log(f"{gid} 识别原文完成（{device or '没看出用的 GPU 还是 CPU'}），用时 {int(time.time() - t)} 秒")
        if is_incremental:
            done_msg = f"增量识别完成（更新 {need_before} 页，复用 {reused_before} 页，{device + '，' if device else ''}用时 {elapsed(t)}），等你翻译"
        else:
            done_msg = f"原文已识别（{device + '，' if device else ''}用时 {elapsed(t)}），等你翻译"
        self.state.update(gid, state="waiting", message=done_msg, partial=None, ocr_reuse=None, ocr_need=None)
        emit("tablet_notice", text=f"{it.get('title') or gid} 的原文识别好了，可以开始翻译")

    def render(self, it: dict) -> None:
        """用 manga-translator-ui 的「导入翻译并渲染」把翻好的文字嵌回图里，译图放进 manga_translator_work\\result，然后打包。"""
        gid = str(it["gid"])
        _, _, work = self.paths(it)
        mtw = work / "manga_translator_work"
        jsons = list((mtw / "json").glob("*_translations.json")) if (mtw / "json").is_dir() else []
        if not jsons:
            self.state.update(gid, state="waiting", message="还没有识别原文（manga_translator_work\\json 是空的），先识别原文再翻译")
            return
        # 命令行模式不会自己放进 result，先渲染到临时文件夹，全部做完再挪过去。
        # 上次停止或被打断时临时文件夹留着，这次跳过已经渲染好的页，接着渲染
        out = mtw / "_tablet_render"
        resume = it.get("partial") == "render" and out.is_dir()
        if resume:
            self.drop_stale_renders(mtw, out)
        else:
            shutil.rmtree(out, ignore_errors=True)
        self.state.update(gid, state="rendering", message=f"正在{'接着' if resume else ''}导入翻译并渲染（{len(jsons)} 页）", partial="render")
        self.changed()
        log(f"{gid} 用 manga-translator-ui {'接着' if resume else ''}导入翻译并渲染：{work}")
        t = time.time()
        done = lambda: sum(1 for p in out.rglob("*") if p.is_file() and is_image(p.name)) if out.is_dir() else 0
        # batch_size=1：做完一页就保存，停下来最多丢正在做的那一页；不加 --overwrite，已经有的页跳过
        device = self.run_mtu(gid, work, dict(load_text=True, ignore_errors=True, batch_concurrent=False, batch_size=1, overwrite=False),
                              "tablet_render.json", ["-o", str(out)], label="正在导入翻译并渲染", done=done)
        made = [p for p in out.rglob("*") if p.is_file() and is_image(p.name)] if out.is_dir() else []
        if not made:
            raise RuntimeError("manga-translator-ui 没有渲染出图片，看看译文 TXT 是不是在 manga_translator_work\\originals 里")
        res = mtw / "result"
        res.mkdir(parents=True, exist_ok=True)
        stems = {p.stem.lower() for p in made}
        for old in res.iterdir():   # 换了输出格式时，同名旧译图（另一种扩展名）不能留着
            if old.is_file() and is_image(old.name) and old.stem.lower() in stems:
                old.unlink()
        for p in made:
            os.replace(p, res / p.name)
        shutil.rmtree(out, ignore_errors=True)
        self.state.update(gid, partial=None)
        log(f"{gid} 渲染完成：{len(made)} 张（{device or '没看出用的 GPU 还是 CPU'}），用时 {int(time.time() - t)} 秒")
        self.pack(self.state.item(gid))

    @staticmethod
    def drop_stale_renders(mtw: Path, out: Path) -> None:
        """接着渲染前，删掉渲染以后译文又改过的页（json 或译文 txt 比译图新），让它们重新渲染。"""
        texts: dict[str, float] = {}
        for p in mtw.rglob("*"):
            if p.is_file() and p.suffix.lower() in (".json", ".txt") and out not in p.parents:
                stem = p.name.removesuffix("_translations.json").rsplit("_", 1)[0] if p.suffix.lower() == ".txt" else p.name.removesuffix("_translations.json")
                texts[stem.lower()] = max(texts.get(stem.lower(), 0), p.stat().st_mtime)
        for img in [p for p in out.rglob("*") if p.is_file() and is_image(p.name)]:
            if texts.get(img.stem.lower(), 0) > img.stat().st_mtime:
                img.unlink()

    def pack(self, it: dict) -> None:
        gid = str(it["gid"])
        _, cbz, _ = self.paths(it)
        results = self.result_images(it)
        if not results:
            self.state.update(gid, state="waiting", message="还没有译图（manga_translator_work\\result 是空的）")
            return
        self.state.update(gid, state="packing", message="正在写回 cbz")
        self.changed()
        orig = self.original(it)
        if not orig.exists():
            shutil.copy2(cbz, orig)
        with zipfile.ZipFile(orig) as src:
            entries = [e for e in src.infolist() if not e.is_dir()]
            images = [e for e in entries if is_image(e.filename)]
            others = [e for e in entries if not is_image(e.filename) and not TMP_CROP.match(Path(e.filename).name)]
            special = len(results) < len(images) * SPECIAL_RATIO
            tmp = cbz.with_name(cbz.name + ".tmp")
            shown = [time.monotonic(), 0]
            total = len(results) if special else len(images)

            def step() -> None:
                shown[1] += 1
                if time.monotonic() - shown[0] >= 0.5:
                    shown[0] = time.monotonic()
                    self.state.update(gid, save=False, message=f"正在写回 cbz {shown[1]}/{total} 页")
                    self.changed()
            with zipfile.ZipFile(tmp, "w", zipfile.ZIP_STORED) as out:
                for e in others:
                    out.writestr(e, src.read(e))
                if special:
                    for i, p in enumerate(results, 1):
                        out.write(p, f"{i:08d}{p.suffix.lower()}")
                        step()
                    pages = len(results)
                else:
                    by_stem = {p.stem.lower(): p for p in results}
                    used = set()
                    for e in sorted(images, key=lambda e: natural_key(e.filename)):
                        stem = Path(e.filename.replace("\\", "/").rsplit("/", 1)[-1]).stem.lower()
                        p = by_stem.get(stem)
                        if p:
                            used.add(p)
                            name = e.filename[: len(e.filename) - len(Path(e.filename).suffix)] + p.suffix.lower()
                            out.write(p, name)
                        else:
                            out.writestr(e, src.read(e))
                        step()
                    for p in results:
                        if p not in used:
                            out.write(p, p.name)
                    pages = len(images) + len([p for p in results if p not in used])
        os.replace(tmp, cbz)
        mode = "只保留译图" if special else "逐页替换"
        log(f"{gid} 打包：译图 {len(results)}/{len(images)}，{mode}")
        self.state.update(gid, state="ready", message=f"已打包（译图 {len(results)}/{len(images)}，{mode}），等平板取回",
                          translated=len(results), pages=pages, packed=datetime.now().isoformat(timespec="seconds"))

    # ---- 配对 ----

    def new_code(self) -> None:
        self.code = f"{secrets.randbelow(1_000_000):06d}"
        self.bad_codes = 0
        emit("tablet_code", code=self.code)

    def device(self, token: str | None) -> str | None:
        if not token:
            return None
        for t, d in self.state.data["tokens"].items():
            if hmac.compare_digest(t, token):
                self.seen[t] = time.time()
                return d.get("device", "平板")
        return None

    def online(self) -> list[str]:
        now = time.time()
        return [self.state.data["tokens"][t].get("device", "平板") for t, at in self.seen.items()
                if now - at < 90 and t in self.state.data["tokens"]]


# ---------------------------------------------------------------- HTTP

class Handler(BaseHTTPRequestHandler):
    bridge: Bridge = None
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):   # 不往 stderr 打访问日志
        pass

    def send_json(self, data, code: int = 200) -> None:
        body = json.dumps(data, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        if self.close_connection:
            self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(body)

    def fail(self, code: int, msg: str) -> None:
        self.close_connection = True   # 请求体可能没读完，不能接着用这个连接
        self.send_json({"error": msg}, code)

    def body_json(self) -> dict:
        n = int(self.headers.get("Content-Length") or 0)
        if n > 1 << 20:
            raise ValueError("请求太大")
        return json.loads(self.rfile.read(n) or b"{}") if n else {}

    def route(self, method: str) -> None:
        url = urlparse(self.path)
        q = {k: v[0] for k, v in parse_qs(url.query).items()}
        parts = [unquote(p) for p in url.path.strip("/").split("/") if p]
        b = self.bridge
        try:
            if parts[:1] == ["local"]:
                if self.client_address[0] not in ("127.0.0.1", "::1"):
                    return self.fail(403, "只接受本机的请求")
                return self.local(method, parts[1:], q)
            if parts == ["pair"] and method == "POST":
                data = self.body_json()
                if not b.code or not hmac.compare_digest(str(data.get("code", "")).strip(), b.code):
                    b.bad_codes += 1
                    if b.bad_codes >= 5:   # 连错 5 次换一个配对码，防止被挨个试
                        log("配对码连续输错 5 次，已换一个新的")
                        b.new_code()
                    return self.fail(403, "配对码不对")
                token = secrets.token_hex(24)
                device = str(data.get("device") or "平板")[:60]
                b.state.data["tokens"][token] = {"device": device, "paired": datetime.now().isoformat(timespec="seconds")}
                b.state.save()
                b.seen[token] = time.time()
                log(f"已和 {device} 配对")
                emit("tablet_notice", text=f"已和 {device} 配对")
                return self.send_json({"token": token, "name": socket.gethostname(), "id": b.state.data["server_id"]})
            auth = self.headers.get("Authorization", "")
            device = b.device(auth[7:] if auth.startswith("Bearer ") else None)
            if not device:
                return self.fail(401, "没有配对，或者配对已失效")
            return self.api(method, parts, q, device)
        except (ValueError, KeyError) as e:
            return self.fail(400, str(e))
        except Exception as e:
            log(f"处理 {method} {url.path} 出错：{e!r}")
            return self.fail(500, str(e))

    def api(self, method: str, parts: list[str], q: dict, device: str) -> None:
        b = self.bridge
        if parts == ["api", "info"]:
            return self.send_json({"name": socket.gethostname(), "id": b.state.data["server_id"], "root": str(b.root),
                                   "version": VERSION, "ocr": b.ocr})
        if parts == ["api", "folders"]:
            return self.send_json(b.folders())
        if parts == ["api", "locate"] and method in ("GET", "POST"):
            if method == "POST":
                raw_items = self.body_json().get("items") or []
                queries = [
                    (str(x.get("gid")), str(x.get("title") or ""), str(x.get("dir") or ""))
                    for x in raw_items if isinstance(x, dict) and is_gid(str(x.get("gid", "")))
                ]
            else:
                queries = [(g, "", "") for g in q.get("gids", "").split(",") if is_gid(g)]
            matches = []
            for g, t, d in queries:
                loc = b.locate_existing(g, title=t, dirname=d)
                if loc:
                    matches.append({
                        "gid": int(g),
                        "folder": loc["folder"],
                        "match": loc["match"],
                        "matched_gid": loc["matched_gid"],
                        "matched_title": loc["matched_title"],
                    })
            return self.send_json({"matches": matches})
        if parts == ["api", "ready"] and method == "GET":
            rows = [b.view(it) for it in b.sorted_items() if it.get("state") == "ready"]
            return self.send_json({"items": rows})
        if parts == ["api", "items"] and method == "GET":
            gids = [g for g in q.get("gids", "").split(",") if is_gid(g)]
            rows = []
            for g in gids:
                it = b.state.item(g)
                rows.append(b.view(it) if it else {"gid": int(g), "state": "gone"})
            return self.send_json({"items": rows})
        if len(parts) < 3 or parts[:2] != ["api", "items"] or not is_gid(parts[2]):
            return self.fail(404, "没有这个接口")
        gid = parts[2]
        rest = parts[3:]
        if rest[:1] == ["files"] and len(rest) == 2 and method == "PUT":
            name = rest[1]
            if name not in (f"{gid}.cbz", "ComicInfo.xml"):
                return self.fail(400, "只收 cbz 和 ComicInfo.xml")
            req_folder, req_dir = safe_name(q["folder"]), safe_name(q.get("dir") or gid)
            if not req_dir.startswith(f"{gid}-"):
                req_dir = safe_name(f"{gid}-{req_dir}")
            if (b.state.item(gid) or {}).get("state") in ("extracting", "ocr", "rendering", "packing"):
                return self.fail(409, "电脑正在处理这一本，等一会儿再发")
            n = int(self.headers["Content-Length"])
            what = "漫画" if name.endswith(".cbz") else name
            title = str(q.get("title") or "")[:300]
            loc = b.locate_existing(gid, title=title, dirname=req_dir)
            if name == "ComicInfo.xml":
                # ComicInfo.xml 总是在 cbz 之后发来；如果刚刚收 cbz 时按封面归位到了别的文件夹，优先跟随 state 里的最终位置
                cur = b.state.item(gid)
                if cur and cur.get("folder") and cur.get("dir"):
                    folder = str(cur["folder"])
                    dirname = str(cur["dir"])
                else:
                    folder = loc["folder"] if loc else req_folder
                    dirname = (loc["dir"] or req_dir) if (loc and loc["match"] == "gid") else req_dir
            else:
                folder = loc["folder"] if loc else req_folder
                dirname = (loc["dir"] or req_dir) if (loc and loc["match"] == "gid") else req_dir
            extra = {"title": title} if title else {}
            if name.endswith(".cbz"):
                extra["received"] = datetime.now().isoformat(timespec="seconds")   # 收的时候就排在列表最上面
            b.keep_taken_count(gid)
            b.state.update(gid, state="receiving", message=f"正在接收{what} 0/{human_size(n)}", folder=folder, dir=dirname,
                           device=device, hidden=False, translated=None, **extra)
            b.changed()
            if name.endswith(".cbz"):
                log(f"{device} 正在发来 {gid}（{human_size(n)}）：{folder}\\{dirname}")
                emit("tablet_notice", text=f"{device} 正在发来 {title or gid}（{human_size(n)}）")
            # 先落盘到根目录下的 .tmp_upload 暂存，收完并做完封面同本检测后再原子移入最终批次目录，绝不留下空文件夹
            stage_dir = b.root / ".tmp_upload"
            stage_dir.mkdir(parents=True, exist_ok=True)
            part = stage_dir / f"{gid}_{safe_name(name)}.part"
            shown = time.monotonic()
            try:
                with part.open("wb") as f:
                    left = n
                    while left > 0:
                        chunk = self.rfile.read(min(left, 1 << 20))
                        if not chunk:
                            raise ValueError("传输中断")
                        f.write(chunk)
                        left -= len(chunk)
                        if time.monotonic() - shown >= 0.5 and left > 0:   # 一秒两次，界面跟着走
                            shown = time.monotonic()
                            done = n - left
                            b.state.update(gid, save=False, message=f"正在接收{what} {human_size(done)}/{human_size(n)}（{done * 100 // n}%）")
                            b.changed()
            except (OSError, ValueError) as e:
                b.state.update(gid, state="error", message=f"接收中断（{e}）")
                b.changed()
                part.unlink(missing_ok=True)
                raise ValueError(f"接收中断：{e}") from e
            # 数据已经收齐：先把进度改成收完，不要停在 99%
            b.state.update(gid, save=False, message=f"已收到{what}（{human_size(n)}），正在校验保存")
            b.changed()

            def waiting(sec: int) -> None:
                b.state.update(gid, save=False, message=f"已收到{what}，文件被其他程序占用（可能是安全软件在扫描），已等 {sec} 秒")
                b.changed()
            try:
                if name.endswith(".cbz"):
                    try:
                        retry_locked(lambda: zipfile.ZipFile(part).close(), on_wait=waiting)   # 能打开才算收到
                    except zipfile.BadZipFile as e:
                        part.unlink(missing_ok=True)
                        b.state.update(gid, state="error", message="收到的 cbz 打不开，请在平板上重新发送")
                        b.changed()
                        raise ValueError("收到的 cbz 打不开") from e
                    # 若按 gid 与标题都没命中，再读取 cbz 前 2 页封面指纹匹配已存在的同本作品（应对生肉/汉化完全不同命名）
                    if loc is None:
                        cbz_hashes = _compute_cbz_cover_hashes(part)
                        if cbz_hashes:
                            cover_loc = b.locate_existing(gid, title=title, dirname=req_dir, cover_hashes=cbz_hashes)
                            if cover_loc:
                                loc = cover_loc
                                folder = cover_loc["folder"]
                                b.state.update(gid, save=False, folder=folder, dir=dirname)
                dest = b.root / folder / dirname
                dest.mkdir(parents=True, exist_ok=True)
                if name.endswith(".cbz"):
                    old = dest / f"{gid}.original.cbz"
                    if old.exists():
                        retry_locked(lambda: old.unlink(missing_ok=True), on_wait=waiting)   # 重新发来的：以新的为原版
                move_into_place(part, dest / name, on_wait=waiting)
            except OSError as e:
                log(f"{gid} 收完但保存失败：{e!r}")
                b.state.update(gid, state="error", message=f"已收完但保存失败（{e}），请在平板上重试")
                b.changed()
                raise ValueError(f"电脑已收完但保存失败：{e}") from e
            relocated = (folder != req_folder)
            if relocated and name.endswith(".cbz") and loc:
                if loc["match"] == "gid":
                    log(f"{gid} 已存在于 {folder}，自动归位覆盖原位置（平板原选 {req_folder}，未重复创建）")
                    emit("tablet_notice", text=f"{title or gid} 已自动归位到原文件夹 {folder}（未在 {req_folder} 重复创建）")
                else:
                    log(f"{gid} 匹配到同本作品 {loc['matched_gid']} 位于 {folder}，自动归位到同一文件夹（平板原选 {req_folder}）")
                    emit("tablet_notice", text=f"{title or gid} 匹配到同本作品，已自动归位到 {folder}")
            b.state.update(gid, state="receiving", folder=folder, dir=dirname,
                           message=f"已收到{what}（{human_size(n)}），等平板说传完")
            b.changed()
            return self.send_json({"ok": True, "bytes": n, "folder": folder, "dir": dirname,
                                   "relocated": relocated, "match": loc["match"] if loc else None})
        if rest == ["received"] and method == "POST":
            data = self.body_json()
            it = b.state.item(gid)
            if not it or not b.paths(it)[1].exists():
                return self.fail(400, "cbz 还没传完")
            it = b.state.update(gid, title=str(data.get("title", ""))[:300], received=datetime.now().isoformat(timespec="seconds"),
                                state="extract_queued", message="等待解压", translated=None)
            log(f"收到 {device} 发来的 {gid}：{it['folder']}\\{it['dir']}")
            b.extract_jobs.put(("extract", gid))
            b.changed()
            return self.send_json(b.view(it))
        it = b.state.item(gid)
        if not it:
            return self.fail(404, "电脑上没有这一本")
        if rest == ["result"] and method == "GET":
            if it.get("state") not in ("ready", "taken"):
                return self.fail(409, "还没打包好")
            cbz = b.paths(it)[1]
            size = cbz.stat().st_size
            self.close_connection = True
            self.send_response(200)
            self.send_header("Content-Type", "application/vnd.comicbook+zip")
            self.send_header("Content-Length", str(size))
            self.send_header("X-Pages", str(it.get("pages") or 0))
            self.send_header("Connection", "close")
            self.end_headers()
            # 边发边在列表里显示进度（和接收时一样，半秒更新一次，不写文件）
            ready = it.get("message")
            done = 0
            shown = 0.0
            try:
                with cbz.open("rb") as f:
                    while chunk := f.read(1 << 20):
                        self.wfile.write(chunk)
                        done += len(chunk)
                        if time.monotonic() - shown >= 0.5 or done == size:
                            shown = time.monotonic()
                            b.state.update(gid, save=False, message=f"{device} 正在取回 {human_size(done)}/{human_size(size)}（{done * 100 // max(size, 1)}%）")
                            b.changed()
                self.wfile.flush()
            except OSError as e:   # 平板断开了：恢复原来的提示，它下次会重新取
                log(f"{gid} {device} 取回中断（{human_size(done)}/{human_size(size)}）：{e}")
                b.state.update(gid, message=f"{device} 取回中断了，平板会再来取" if done else ready)
                b.changed()
                raise
            b.state.update(gid, save=False, message=f"已发给 {device}，等它确认收好")
            b.changed()
            return
        if rest == ["taken"] and method == "POST":
            count = int(it.get("taken_count") or 0) + 1
            b.state.update(gid, state="taken", message=f"{device} 已取回", taken_count=count)
            emit("tablet_notice", text=f"{device} 已取回 {it.get('title') or gid}" + (f"（第 {count} 版）" if count > 1 else ""))
            b.changed()
            return self.send_json(b.view(it))
        if rest == ["failed"] and method == "POST":
            # The tablet could not take the result back (network, disk full...): show why here; the file stays,
            # and the tablet takes it again the next time the app or its 「电脑翻译」 page opens
            reason = str(self.body_json().get("message") or "").strip()[:200] or "原因不明"
            b.state.update(gid, message=f"{device} 取回失败：{reason}（平板下次打开「电脑翻译」会再取）")
            emit("tablet_notice", text=f"{device} 取回 {it.get('title') or gid} 失败：{reason}")
            b.changed()
            return self.send_json({"ok": True})
        if not rest and method == "DELETE":
            b.state.update(gid, hidden=True, message=f"{device} 撤销了")
            log(f"{device} 撤销了 {gid}（文件留在 {it['folder']}\\{it['dir']}）")
            b.changed()
            return self.send_json({"ok": True})
        return self.fail(404, "没有这个接口")

    def local(self, method: str, parts: list[str], q: dict) -> None:
        b = self.bridge
        if parts == ["items"]:
            return self.send_json({"items": b.sorted_views(), "code": b.code,
                                   "online": b.online(), "paired": len(b.state.data["tokens"]),
                                   "hidden_count": b.hidden_count()})
        if parts == ["hidden"] and method == "GET":
            return self.send_json({"items": [b.hidden_view(it) for it in b.hidden_items()]})
        if parts == ["restore"] and method == "POST":
            gids = [str(g) for g in self.body_json().get("gids", [])]
            restored = []
            for g in gids:
                it = b.state.item(g)
                if not it or not it.get("hidden"):
                    continue
                kv = {"hidden": False}
                if it.get("state") == "waiting" and (it.get("message") or "").endswith("撤销了"):
                    kv["message"] = "等你翻译"
                b.state.update(g, **kv)
                restored.append(it["gid"])
            if restored:
                threading.Thread(target=b.backfill_cover_hashes, daemon=True).start()
                log(f"已从已移出记录恢复 {len(restored)} 本：{', '.join(map(str, restored))}")
                b.changed()
            return self.send_json({"ok": True, "restored": restored})
        if parts == ["purge"] and method == "POST":
            gids = [str(g) for g in self.body_json().get("gids", [])]
            purged = []
            with b.state.lock:
                for g in gids:
                    it = b.state.item(g)
                    if not it or not it.get("hidden"):
                        continue
                    b.state.items.pop(g, None)
                    purged.append(it["gid"])
                if purged:
                    b.state.save()
            if purged:
                log(f"已彻底清除 {len(purged)} 条已移出记录（本地文件未改动）：{', '.join(map(str, purged))}")
                b.changed()
            return self.send_json({"ok": True, "purged": purged})
        if parts == ["newcode"] and method == "POST":
            b.new_code()
            return self.send_json({"code": b.code})
        if parts == ["pack"] and method == "POST":
            gids = [str(g) for g in self.body_json().get("gids", [])]
            queued_gids, empty_gids = [], []
            for g in gids:
                it = b.state.item(g)
                if not it:
                    continue
                if not b.result_images(it):
                    empty_gids.append(it["gid"])
                    continue
                b.keep_taken_count(g)
                b.state.update(g, state="pack_queued", message="等待打包")
                b.jobs.put(("pack", g))
                queued_gids.append(it["gid"])
            if queued_gids:
                b.changed()
            return self.send_json({"ok": True, "queued": queued_gids, "empty": empty_gids})
        if parts in (["remove"], ["ocr"], ["render"]) and method == "POST":
            gids = [str(g) for g in self.body_json().get("gids", [])]
            queued = {"ocr": ("ocr_queued", "等待识别原文"),
                      "render": ("render_queued", "等待导入翻译并渲染")}
            for g in gids:
                if not b.state.item(g):
                    continue
                if parts == ["remove"]:
                    b.state.update(g, hidden=True)
                else:
                    state, message = queued[parts[0]]
                    b.keep_taken_count(g)
                    extra_kv = {"ocr_reuse": None, "ocr_need": None} if parts[0] == "ocr" else {}
                    b.state.update(g, state=state, message=message, **extra_kv)
                    b.jobs.put((parts[0], g))
            b.changed()
            return self.send_json({"ok": True})
        if parts == ["stop"] and method == "POST":
            for g in [str(g) for g in self.body_json().get("gids", [])]:
                it = b.state.item(g)
                if not it:
                    continue
                if b.running == g:   # 正在跑：结束 manga-translator-ui，任务自己把状态改成已停止
                    b.stop_requested.add(g)
                elif it.get("state") in ("ocr_queued", "render_queued"):
                    what = "识别原文" if it["state"] == "ocr_queued" else "渲染"
                    b.state.update(g, state="stopped", message=f"已取消{what}（还没开始）")
            b.changed()
            return self.send_json({"ok": True})
        if parts == ["unpair"] and method == "POST":
            b.state.data["tokens"] = {}
            b.state.save()
            return self.send_json({"ok": True})
        return self.fail(404, "没有这个接口")

    def do_GET(self):
        self.route("GET")

    def do_POST(self):
        self.route("POST")

    def do_PUT(self):
        self.route("PUT")

    def do_DELETE(self):
        self.route("DELETE")


def local_ips() -> list[str]:
    ips = set()
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            ips.add(info[4][0])
    except OSError:
        pass
    try:   # 默认路由那张网卡的地址
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.connect(("10.255.255.255", 1))
        ips.add(s.getsockname()[0])
        s.close()
    except OSError:
        pass
    return sorted(ip for ip in ips if not ip.startswith("127."))


def discovery(bridge: Bridge) -> None:
    """平板在局域网里广播 EHV-TABLET-DISCOVER，这里回一个 JSON 告诉它端口和电脑名。"""
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    s.bind(("0.0.0.0", bridge.port))
    reply = json.dumps({"app": "ehuploader", "name": socket.gethostname(), "port": bridge.port,
                        "id": bridge.state.data["server_id"], "version": VERSION}).encode("utf-8")
    while True:
        try:
            data, addr = s.recvfrom(256)
            if data.strip() == DISCOVER:
                s.sendto(reply, addr)
        except OSError:
            time.sleep(1)


class ExclusiveHTTPServer(ThreadingHTTPServer):
    """Windows 下禁止两个 tablet_bridge 同时绑定同一个端口互相抢请求。"""
    allow_reuse_address = False

    def server_bind(self) -> None:
        if os.name == "nt" and hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        super().server_bind()


def watch_parent(ppid: int) -> None:
    """监控父进程 EHUploader.exe：哪怕它被强杀或崩溃，这里也立刻退出释放端口，不留孤儿进程。"""
    if os.name != "nt" or ppid <= 0:
        return
    SYNCHRONIZE = 0x00100000
    INFINITE = 0xFFFFFFFF
    k32 = ctypes.windll.kernel32
    handle = k32.OpenProcess(SYNCHRONIZE, False, ppid)
    if not handle:
        os._exit(0)
    try:
        k32.WaitForSingleObject(handle, INFINITE)
    finally:
        k32.CloseHandle(handle)
    os._exit(0)


def main() -> None:
    ap = argparse.ArgumentParser(description="平板收发：接收 EhViewer 发来的漫画，翻译后打包等平板取回")
    ap.add_argument("--root", required=True, help="漫画根目录（下面是日期批次文件夹）")
    ap.add_argument("--port", type=int, default=38765)
    ap.add_argument("--ocr", action="store_true", help="解压后用 manga-translator-ui 自动识别原文")
    ap.add_argument("--parent-pid", type=int, default=0, help="父进程 PID（退出时自动结束本服务）")
    args = ap.parse_args()
    if args.parent_pid > 0:
        threading.Thread(target=watch_parent, args=(args.parent_pid,), daemon=True).start()
    root = Path(args.root)
    if not root.is_dir():
        emit("fatal", text=f"漫画根目录不存在：{root}")
        sys.exit(1)
    bridge = Bridge(root, args.port, args.ocr)
    Handler.bridge = bridge
    try:
        server = ExclusiveHTTPServer(("0.0.0.0", args.port), Handler)
    except OSError as e:
        emit("fatal", text=f"端口 {args.port} 打不开（可能已经有一个在运行）：{e}")
        sys.exit(1)
    server.daemon_threads = True
    threading.Thread(target=bridge.worker, daemon=True).start()
    threading.Thread(target=bridge.worker, args=(bridge.extract_jobs,), daemon=True).start()
    threading.Thread(target=discovery, args=(bridge,), daemon=True).start()
    # 上次没做完的接着做（程序关掉时正在解压、识别或打包的）
    for gid, it in bridge.state.items.items():
        if it.get("state") in ("extract_queued", "extracting"):
            bridge.extract_jobs.put(("extract", gid))
        elif it.get("state") == "ocr_queued":
            bridge.jobs.put(("ocr", gid))
        elif it.get("state") in ("pack_queued", "packing"):
            bridge.jobs.put(("pack", gid))
        elif it.get("state") == "render_queued":
            bridge.jobs.put(("render", gid))
        elif it.get("state") in ("ocr", "rendering"):
            # 程序关掉（或进程被结束）时正在识别、渲染的：不自动重跑这种很久的活，等用户点了再接着做
            what, button = Bridge.RESUME_BUTTON["ocr" if it["state"] == "ocr" else "render"]
            bridge.state.update(gid, state="stopped", message=f"上次{what}被打断了，再点「{button}」从没做完的页接着做")
        elif it.get("state") == "receiving":
            bridge.state.update(gid, state="error", message="上次没传完，请在平板上重新发送")
    # 在别处解压好、没经过这里解压的老记录没有页数：按工作文件夹里的原图张数补上
    filled = bridge.backfill_pages()
    if filled:
        log(f"补上 {filled} 条记录缺少的页数")
    ips = local_ips()
    log(f"平板收发已开启：{', '.join(ips) or '本机'} 端口 {args.port}，收到的漫画放进 {root}")
    emit("tablet_ready", port=args.port, ips=ips, name=socket.gethostname(), code=bridge.code, root=str(root))
    bridge.changed()
    threading.Thread(target=bridge.backfill_cover_hashes, daemon=True).start()
    server.serve_forever()


if __name__ == "__main__":
    main()
