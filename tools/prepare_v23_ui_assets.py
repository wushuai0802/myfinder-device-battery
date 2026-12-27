"""Prepare MyFinder v2.3 UI assets as .NET Framework 4.x GDI+-native PNG-8 (PLTE + tRNS).

Why this tool exists
--------------------
* ``System.Drawing`` / ``gdiplus.dll`` on .NET Framework 4.x cannot decode WebP, so every
  runtime asset must be a format GDI+ decodes natively. Indexed 8-bit PNG with a ``tRNS``
  chunk keeps per-entry alpha (smooth anti-aliased edges) and loads as
  ``Format8bppIndexed`` / ``Format32bppArgb`` through ``new Bitmap(stream)``.
* The release ZIP has a hard ``< 10.0 MB`` gate (``scripts/Package.ps1``), so the Phase 1
  RGBA masters (~8.2 MB) are reduced here: badges/stamps/voxel sheets become 256-colour PNG-8
  (lossless when <= 255 colours), and large photographic shells become baseline JPEG (RGB) plus a
  PNG-8 alpha mask whenever that pair is clearly smaller than the PNG-8 candidate.

Zero third-party dependencies: PNG decode/encode and the baseline JPEG encoder are pure Python +
``zlib``; quantization is a weighted median-cut in premultiplied RGBA space followed by Lloyd
(k-means) refinement. Output is deterministic for identical sources.
Sources are read-only; outputs go to ``assets/ui-v2/`` with ``manifest.json`` and ``BUDGET.md``.

Usage::

    python -B tools/prepare_v23_ui_assets.py               # rebuild assets/ui-v2
    python -B tools/prepare_v23_ui_assets.py --verify      # verify existing outputs only
"""
from __future__ import annotations

import argparse
import bisect
import glob
import hashlib
import io
import json
import math
import struct
import sys
import time
import zipfile
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_OUT = ROOT / "assets" / "ui-v2"
DEFAULT_TASKS = Path(r"D:\AIWorkspace\Paseo\myfinder-atk-battery\tasks")
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"

# Hard budget for the whole assets/ui-v2 payload (PNG bytes on disk).
UI_V2_BUDGET_BYTES = 1_150_000
# scripts/Package.ps1: if($zipBytes -ge 10485760){throw ...}
PACKAGE_ZIP_LIMIT_BYTES = 10_485_760
# Local v2.2.0 release archive (E:\AIArchive\Paseo\myfinder-atk-battery\releases\v2.2.0-local),
# built 47 s before HEAD 6d2cdc50 ("slim PNG previews").
BASELINE_V220_ZIP_BYTES = 9_988_848

# Source groups (globs relative to the read-only Phase 1 tasks root). "tier": "auto" derives the tier
# from the material in the file name; "jpeg": True allows the JPEG + alpha-mask candidate.
GROUPS = [
    {"group": "b1-badge-18", "glob": r"20261226-b1-astra-zeroctx\88f35c7b7c906bed3c22\outputs\badges-2x\Titanium\18px\*.png",
     "prefix": "b1-titanium-18-", "colors": 256, "tier": "supporter"},
    {"group": "b1-badge-96", "glob": r"20261226-b1-astra-zeroctx\88f35c7b7c906bed3c22\outputs\badges-2x\Titanium\96px\*.png",
     "prefix": "b1-titanium-96-", "colors": 256, "tier": "supporter"},
    {"group": "b3-stamp", "glob": r"20261227-b1b3-perks-qq-stamps\88f35c7b7c906bed3c22\outputs\stamp-*-2x.png",
     "prefix": "b3-", "colors": 256, "tier": "auto"},
    {"group": "p1-shell", "glob": r"20261227-p1-taskbar-widget\88f35c7b7c906bed3c22\outputs\p1-shells\*.png",
     "prefix": "", "colors": 256, "tier": "auto", "jpeg": True},
    {"group": "p2-shell", "glob": r"20261227-p2-airpop\88f35c7b7c906bed3c22\outputs\p2-shells\*.png",
     "prefix": "", "colors": 256, "tier": "auto", "jpeg": True},
    {"group": "p4-chassis", "glob": r"20261227-p4-realistic-photo\88f35c7b7c906bed3c22\outputs\chassis-r*.png",
     "prefix": "p4-", "colors": 256, "tier": "auto", "jpeg": True},
    {"group": "p5-cardframe", "glob": r"20261227-p5-card-frame\88f35c7b7c906bed3c22\outputs\cardframe-*.png",
     "prefix": "p5-", "colors": 256, "tier": "auto", "jpeg": True},
    {"group": "p6-console-5cav", "glob": r"20261227-p6-acoustic-console\88f35c7b7c906bed3c22\outputs\console-5cav-*.png",
     "prefix": "p6-", "colors": 256, "tier": "auto", "jpeg": True},
    {"group": "p7-voxel64-sheet", "glob": r"20261227-p7-pixel-companions\88f35c7b7c906bed3c22\outputs\sprites-v5\pet-*-voxel64-sheet.png",
     "prefix": "p7-", "colors": 256, "tier": "any"},
]
EXPECTED_COUNTS = {
    "b1-badge-18": 13, "b1-badge-96": 13, "b3-stamp": 2, "p1-shell": 9, "p2-shell": 6,
    "p4-chassis": 3, "p5-cardframe": 3, "p6-console-5cav": 3, "p7-voxel64-sheet": 6,
}
EXPECTED_TOTAL = 58
# Large photographic shells may ship as baseline JPEG (RGB) + PNG-8 alpha mask when that pair is
# clearly smaller than the PNG-8 candidate. Both halves are GDI+-native on .NET Framework 4.x.
JPEG_QUALITY = 85
JPEG_MIN_SAVING = 0.80  # pick JPEG+alpha only if <= 80% of the PNG-8 candidate bytes


def log(msg: str) -> None:
    sys.stdout.write(msg + "\n")
    sys.stdout.flush()


# --------------------------------------------------------------------------------------------
# PNG decode (pure Python)
# --------------------------------------------------------------------------------------------
def _chunks(data: bytes):
    if data[:8] != PNG_SIGNATURE:
        raise ValueError("not a PNG file")
    pos = 8
    while pos + 8 <= len(data):
        length, ctype = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + length]
        crc = struct.unpack(">I", data[pos + 8 + length:pos + 12 + length])[0]
        if zlib.crc32(ctype + body) & 0xFFFFFFFF != crc:
            raise ValueError("PNG CRC mismatch in chunk " + ctype.decode("latin-1"))
        yield ctype, body
        pos += 12 + length
        if ctype == b"IEND":
            break


def _unfilter(raw: bytes, width: int, height: int, bpp: int) -> bytearray:
    stride = width * bpp
    out = bytearray(stride * height)
    prev = bytearray(stride)
    pos = 0
    for y in range(height):
        ftype = raw[pos]
        line = bytearray(raw[pos + 1:pos + 1 + stride])
        pos += 1 + stride
        if ftype == 0:
            pass
        elif ftype == 1:
            for i in range(bpp, stride):
                line[i] = (line[i] + line[i - bpp]) & 0xFF
        elif ftype == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif ftype == 3:
            for i in range(stride):
                left = line[i - bpp] if i >= bpp else 0
                line[i] = (line[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif ftype == 4:
            for i in range(stride):
                if i >= bpp:
                    a = line[i - bpp]
                    c = prev[i - bpp]
                else:
                    a = 0
                    c = 0
                b = prev[i]
                p = a + b - c
                pa = p - a if p > a else a - p
                pb = p - b if p > b else b - p
                pc = p - c if p > c else c - p
                if pa <= pb and pa <= pc:
                    pred = a
                elif pb <= pc:
                    pred = b
                else:
                    pred = c
                line[i] = (line[i] + pred) & 0xFF
        else:
            raise ValueError("unsupported PNG filter type %d" % ftype)
        out[y * stride:(y + 1) * stride] = line
        prev = line
    return out


def decode_png_rgba(data: bytes):
    """Return (width, height, bytearray RGBA) for 8-bit non-interlaced PNGs (types 0/2/3/4/6)."""
    ihdr = None
    idat = []
    plte = b""
    trns = b""
    for ctype, body in _chunks(data):
        if ctype == b"IHDR":
            ihdr = struct.unpack(">IIBBBBB", body)
        elif ctype == b"IDAT":
            idat.append(body)
        elif ctype == b"PLTE":
            plte = body
        elif ctype == b"tRNS":
            trns = body
    if ihdr is None:
        raise ValueError("missing IHDR")
    width, height, depth, ctype, _, _, interlace = ihdr
    if depth != 8 or interlace != 0:
        raise ValueError("only 8-bit non-interlaced PNG sources are supported")
    bpp = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[ctype]
    px = _unfilter(zlib.decompress(b"".join(idat)), width, height, bpp)
    if ctype == 6:
        return width, height, px
    rgba = bytearray(width * height * 4)
    if ctype == 2:
        rgba[0::4] = px[0::3]
        rgba[1::4] = px[1::3]
        rgba[2::4] = px[2::3]
        rgba[3::4] = b"\xff" * (width * height)
    elif ctype == 0:
        rgba[0::4] = px
        rgba[1::4] = px
        rgba[2::4] = px
        rgba[3::4] = b"\xff" * (width * height)
    elif ctype == 4:
        rgba[0::4] = px[0::2]
        rgba[1::4] = px[0::2]
        rgba[2::4] = px[0::2]
        rgba[3::4] = px[1::2]
    else:
        alphas = list(trns) + [255] * (256 - len(trns))
        for i, idx in enumerate(px):
            o = i * 4
            rgba[o] = plte[idx * 3]
            rgba[o + 1] = plte[idx * 3 + 1]
            rgba[o + 2] = plte[idx * 3 + 2]
            rgba[o + 3] = alphas[idx]
    return width, height, rgba


# --------------------------------------------------------------------------------------------
# Quantization: weighted median cut in premultiplied space + Lloyd refinement
# --------------------------------------------------------------------------------------------
# sqrt of perceptual weights applied up-front so plain squared Euclidean distance works.
W_R, W_G, W_B, W_A = 0.75, 1.0, 0.6, 1.15


def _histogram(rgba: bytearray, shift: int):
    """Histogram of non-transparent pixels keyed on (8-shift)-bit RGBA. Returns dict key->[n,r,g,b,a]."""
    hist = {}
    get = hist.get
    bits = 8 - shift
    n = len(rgba)
    for o in range(0, n, 4):
        a = rgba[o + 3]
        if a == 0:
            continue
        r = rgba[o]
        g = rgba[o + 1]
        b = rgba[o + 2]
        key = ((((((r >> shift) << bits) | (g >> shift)) << bits) | (b >> shift)) << bits) | (a >> shift)
        e = get(key)
        if e is None:
            hist[key] = [1, r, g, b, a]
        else:
            e[0] += 1
            e[1] += r
            e[2] += g
            e[3] += b
            e[4] += a
    return hist


def _to_space(r: float, g: float, b: float, a: float):
    k = a / 255.0
    return (r * k * W_R, g * k * W_G, b * k * W_B, a * W_A)


def _from_space(x0: float, x1: float, x2: float, x3: float):
    a = x3 / W_A
    if a <= 0.5:
        return (0, 0, 0, 0)
    k = 255.0 / a
    r = min(255, max(0, int(round(x0 / W_R * k))))
    g = min(255, max(0, int(round(x1 / W_G * k))))
    b = min(255, max(0, int(round(x2 / W_B * k))))
    return (r, g, b, min(255, max(1, int(round(a)))))


def _median_cut(points, weights, k: int):
    """points: list of 4-tuples; weights: list of ints. Returns list of boxes (lists of indices)."""
    def box_stats(idx):
        tw = 0
        s = [0.0, 0.0, 0.0, 0.0]
        q = [0.0, 0.0, 0.0, 0.0]
        for i in idx:
            w = weights[i]
            p = points[i]
            tw += w
            for d in range(4):
                v = p[d]
                s[d] += w * v
                q[d] += w * v * v
        var = [q[d] - s[d] * s[d] / tw for d in range(4)] if tw else [0.0] * 4
        return tw, var

    boxes = [list(range(len(points)))]
    stats = [box_stats(boxes[0])]
    while len(boxes) < k:
        best = -1
        best_score = 0.0
        for bi, (tw, var) in enumerate(stats):
            if len(boxes[bi]) < 2:
                continue
            score = sum(var)
            if score > best_score:
                best_score = score
                best = bi
        if best < 0:
            break
        idx = boxes[best]
        var = stats[best][1]
        axis = max(range(4), key=lambda d: var[d])
        idx.sort(key=lambda i: points[i][axis])
        half = stats[best][0] / 2.0
        acc = 0
        cut = 1
        for j, i in enumerate(idx):
            acc += weights[i]
            if acc >= half:
                cut = j + 1
                break
        cut = max(1, min(len(idx) - 1, cut))
        left, right = idx[:cut], idx[cut:]
        boxes[best] = left
        stats[best] = box_stats(left)
        boxes.append(right)
        stats.append(box_stats(right))
    return boxes


class _Nearest:
    """Pruned nearest-neighbour search over a palette sorted on the first coordinate."""

    def __init__(self, palette_pts):
        order = sorted(range(len(palette_pts)), key=lambda i: palette_pts[i][0])
        self.order = order
        self.pts = [palette_pts[i] for i in order]
        self.xs = [p[0] for p in self.pts]

    def query(self, p):
        xs = self.xs
        pts = self.pts
        n = len(pts)
        x0, x1, x2, x3 = p
        start = bisect.bisect_left(xs, x0)
        best = 1e30
        besti = 0
        lo = start - 1
        hi = start
        while lo >= 0 or hi < n:
            if hi < n:
                dx = xs[hi] - x0
                if dx * dx >= best:
                    hi = n
                else:
                    q = pts[hi]
                    d1 = q[1] - x1
                    d2 = q[2] - x2
                    d3 = q[3] - x3
                    d = dx * dx + d1 * d1 + d2 * d2 + d3 * d3
                    if d < best:
                        best = d
                        besti = hi
                    hi += 1
            if lo >= 0:
                dx = x0 - xs[lo]
                if dx * dx >= best:
                    lo = -1
                else:
                    q = pts[lo]
                    d1 = q[1] - x1
                    d2 = q[2] - x2
                    d3 = q[3] - x3
                    d = dx * dx + d1 * d1 + d2 * d2 + d3 * d3
                    if d < best:
                        best = d
                        besti = lo
                    lo -= 1
        return self.order[besti], best


def _exact_palette(width: int, height: int, rgba: bytearray, colors: int):
    """Lossless path for pixel art: returns (palette, indices) or None when > colors-1 unique colours."""
    seen = {}
    n = width * height
    for i in range(n):
        o = i * 4
        if rgba[o + 3] == 0:
            continue
        key = bytes(rgba[o:o + 4])
        if key not in seen:
            seen[key] = 0
            if len(seen) > colors - 1:
                return None
    ordered = sorted(seen, key=lambda k: (k[3] == 255, k[3], 299 * k[0] + 587 * k[1] + 114 * k[2]))
    palette = [(0, 0, 0, 0)] + [tuple(k) for k in ordered]
    lut = {k: i + 1 for i, k in enumerate(ordered)}
    indices = bytearray(n)
    for i in range(n):
        o = i * 4
        if rgba[o + 3]:
            indices[i] = lut[bytes(rgba[o:o + 4])]
    return palette, indices


def quantize(width: int, height: int, rgba: bytearray, colors: int = 256, iterations: int = 4):
    """Return (palette [(r,g,b,a)...], indices bytearray). Index 0 is fully transparent."""
    exact = _exact_palette(width, height, rgba, colors)
    if exact is not None:
        return exact
    shift = 1
    hist = _histogram(rgba, shift)
    while len(hist) > 48000 and shift < 3:
        shift += 1
        hist = _histogram(rgba, shift)
    keys = list(hist.keys())
    weights = []
    points = []
    for key in keys:
        n, r, g, b, a = hist[key]
        weights.append(n)
        points.append(_to_space(r / n, g / n, b / n, a / n))
    k = max(1, colors - 1)  # slot 0 is reserved for fully transparent pixels
    if len(points) <= k:
        centers = list(points)
    else:
        boxes = _median_cut(points, weights, k)
        centers = []
        for box in boxes:
            tw = 0
            s = [0.0, 0.0, 0.0, 0.0]
            for i in box:
                w = weights[i]
                tw += w
                p = points[i]
                for d in range(4):
                    s[d] += w * p[d]
            centers.append(tuple(v / tw for v in s))
        for _ in range(iterations):
            nn = _Nearest(centers)
            acc = [[0, 0.0, 0.0, 0.0, 0.0] for _ in centers]
            for i, p in enumerate(points):
                ci, _d = nn.query(p)
                e = acc[ci]
                w = weights[i]
                e[0] += w
                e[1] += w * p[0]
                e[2] += w * p[1]
                e[3] += w * p[2]
                e[4] += w * p[3]
            centers = [(e[1] / e[0], e[2] / e[0], e[3] / e[0], e[4] / e[0]) if e[0] else centers[ci]
                       for ci, e in enumerate(acc)]
    # Snap: entries whose alpha is >= 254.5 become exactly opaque; dedupe identical colours.
    raw_palette = [_from_space(*c) for c in centers]
    final_pts = [_to_space(*c) for c in raw_palette]
    nn = _Nearest(final_pts)
    key_to_center = {}
    for i, key in enumerate(keys):
        key_to_center[key] = nn.query(points[i])[0]
    # Order palette: transparent slot, translucent entries (shortest tRNS), then opaque by luma.
    used = sorted(set(key_to_center.values()))
    translucent = sorted((ci for ci in used if raw_palette[ci][3] < 255), key=lambda ci: raw_palette[ci][3])
    opaque = sorted((ci for ci in used if raw_palette[ci][3] == 255),
                    key=lambda ci: 299 * raw_palette[ci][0] + 587 * raw_palette[ci][1] + 114 * raw_palette[ci][2])
    palette = [(0, 0, 0, 0)]
    remap = {}
    for ci in translucent + opaque:
        remap[ci] = len(palette)
        palette.append(raw_palette[ci])
    lut = {key: remap[ci] for key, ci in key_to_center.items()}
    bits = 8 - shift
    indices = bytearray(width * height)
    n = width * height
    for i in range(n):
        o = i * 4
        a = rgba[o + 3]
        if a == 0:
            continue
        key = (((((((rgba[o] >> shift) << bits) | (rgba[o + 1] >> shift)) << bits) | (rgba[o + 2] >> shift)) << bits)
               | (a >> shift))
        indices[i] = lut[key]
    return palette, indices


def premultiplied_psnr(rgba: bytearray, palette, indices: bytearray) -> float:
    se = 0
    n = len(indices)
    for i in range(n):
        o = i * 4
        a0 = rgba[o + 3]
        p = palette[indices[i]]
        a1 = p[3]
        for c in range(3):
            d = (rgba[o + c] * a0 - p[c] * a1) / 255.0
            se += d * d
        d = a0 - a1
        se += d * d
    mse = se / (n * 4.0)
    if mse <= 1e-12:
        return 99.0
    return 10.0 * math.log10(255.0 * 255.0 / mse)


# --------------------------------------------------------------------------------------------
# PNG-8 encode (PLTE + tRNS)
# --------------------------------------------------------------------------------------------
def _chunk(ctype: bytes, body: bytes) -> bytes:
    return struct.pack(">I", len(body)) + ctype + body + struct.pack(">I", zlib.crc32(ctype + body) & 0xFFFFFFFF)


def _filter_rows(width: int, height: int, indices: bytearray, mode: str) -> bytes:
    out = bytearray()
    prev = bytearray(width)
    for y in range(height):
        row = indices[y * width:(y + 1) * width]
        if mode == "none":
            out.append(0)
            out += row
        elif mode == "up":
            out.append(2)
            out += bytes((row[i] - prev[i]) & 0xFF for i in range(width))
        else:  # "sub"
            out.append(1)
            out += bytes((row[i] - (row[i - 1] if i else 0)) & 0xFF for i in range(width))
        prev = row
    return bytes(out)


def encode_png8(width: int, height: int, palette, indices: bytearray) -> bytes:
    if len(palette) > 256:
        raise ValueError("palette larger than 256 entries")
    plte = b"".join(bytes(p[:3]) for p in palette)
    alphas = [p[3] for p in palette]
    last = max((i for i, a in enumerate(alphas) if a < 255), default=-1)
    trns = bytes(alphas[:last + 1])
    best = None
    for mode in ("none", "sub", "up"):
        raw = _filter_rows(width, height, indices, mode)
        for strategy in (zlib.Z_DEFAULT_STRATEGY, zlib.Z_FILTERED):
            co = zlib.compressobj(9, zlib.DEFLATED, 15, 9, strategy)
            comp = co.compress(raw) + co.flush()
            if best is None or len(comp) < len(best):
                best = comp
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 3, 0, 0, 0)
    parts = [PNG_SIGNATURE, _chunk(b"IHDR", ihdr), _chunk(b"PLTE", plte)]
    if trns:
        parts.append(_chunk(b"tRNS", trns))
    parts.append(_chunk(b"IDAT", best))
    parts.append(_chunk(b"IEND", b""))
    return b"".join(parts)


def zip_deflated_size(data: bytes) -> int:
    co = zlib.compressobj(9, zlib.DEFLATED, -15)
    return min(len(co.compress(data) + co.flush()), len(data))


# --------------------------------------------------------------------------------------------
# Baseline JPEG encoder (pure Python, JFIF, YCbCr 4:2:0, per-image optimal Huffman tables)
# --------------------------------------------------------------------------------------------
ZIGZAG = [0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6,
          7, 14, 21, 28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31,
          39, 46, 53, 60, 61, 54, 47, 55, 62, 63]
STD_LUMA_Q = [16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56,
              14, 17, 22, 29, 51, 87, 80, 62, 18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92,
              49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99]
STD_CHROMA_Q = [17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99,
                47, 66, 99, 99, 99, 99, 99, 99] + [99] * 32
AAN_SCALE = [1.0, 1.387039845, 1.306562965, 1.175875602, 1.0, 0.785694958, 0.541196100, 0.275899379]


def _scaled_qtable(base, quality: int):
    quality = max(1, min(100, quality))
    scale = 5000 // quality if quality < 50 else 200 - quality * 2
    return [max(1, min(255, (q * scale + 50) // 100)) for q in base]


def _fdct_quant(block, divisors):
    """In-place AAN float forward DCT on 64 level-shifted samples, then quantize. Returns 64 ints (natural)."""
    d = block
    for r in range(0, 64, 8):
        d0, d1, d2, d3, d4, d5, d6, d7 = d[r:r + 8]
        t0 = d0 + d7; t7 = d0 - d7; t1 = d1 + d6; t6 = d1 - d6
        t2 = d2 + d5; t5 = d2 - d5; t3 = d3 + d4; t4 = d3 - d4
        t10 = t0 + t3; t13 = t0 - t3; t11 = t1 + t2; t12 = t1 - t2
        d[r] = t10 + t11; d[r + 4] = t10 - t11
        z1 = (t12 + t13) * 0.707106781
        d[r + 2] = t13 + z1; d[r + 6] = t13 - z1
        t10 = t4 + t5; t11 = t5 + t6; t12 = t6 + t7
        z5 = (t10 - t12) * 0.382683433
        z2 = 0.541196100 * t10 + z5; z4 = 1.306562965 * t12 + z5; z3 = t11 * 0.707106781
        z11 = t7 + z3; z13 = t7 - z3
        d[r + 5] = z13 + z2; d[r + 3] = z13 - z2; d[r + 1] = z11 + z4; d[r + 7] = z11 - z4
    for c in range(8):
        d0 = d[c]; d1 = d[c + 8]; d2 = d[c + 16]; d3 = d[c + 24]
        d4 = d[c + 32]; d5 = d[c + 40]; d6 = d[c + 48]; d7 = d[c + 56]
        t0 = d0 + d7; t7 = d0 - d7; t1 = d1 + d6; t6 = d1 - d6
        t2 = d2 + d5; t5 = d2 - d5; t3 = d3 + d4; t4 = d3 - d4
        t10 = t0 + t3; t13 = t0 - t3; t11 = t1 + t2; t12 = t1 - t2
        d[c] = t10 + t11; d[c + 32] = t10 - t11
        z1 = (t12 + t13) * 0.707106781
        d[c + 16] = t13 + z1; d[c + 48] = t13 - z1
        t10 = t4 + t5; t11 = t5 + t6; t12 = t6 + t7
        z5 = (t10 - t12) * 0.382683433
        z2 = 0.541196100 * t10 + z5; z4 = 1.306562965 * t12 + z5; z3 = t11 * 0.707106781
        z11 = t7 + z3; z13 = t7 - z3
        d[c + 40] = z13 + z2; d[c + 24] = z13 - z2; d[c + 8] = z11 + z4; d[c + 56] = z11 - z4
    out = [0] * 64
    for i in range(64):
        v = d[i] / divisors[i]
        out[i] = int(v + 0.5) if v >= 0 else -int(-v + 0.5)
    return out


_IDCT_M = [[(0.5 / math.sqrt(2.0) if u == 0 else 0.5) * math.cos((2 * x + 1) * u * math.pi / 16)
            for u in range(8)] for x in range(8)]


def _idct(coefs, qtable):
    """Reference inverse DCT (dequantized natural-order coefficients) -> 64 samples (+128, clamped)."""
    f = [coefs[i] * qtable[i] for i in range(64)]
    if not any(f[1:]):
        v = int(round(f[0] / 8.0 + 128))
        v = 0 if v < 0 else 255 if v > 255 else v
        return [v] * 64
    M = _IDCT_M
    tmp = [0.0] * 64
    for r in range(8):
        row = f[r * 8:r * 8 + 8]
        for x in range(8):
            m = M[x]
            tmp[r * 8 + x] = (m[0] * row[0] + m[1] * row[1] + m[2] * row[2] + m[3] * row[3]
                              + m[4] * row[4] + m[5] * row[5] + m[6] * row[6] + m[7] * row[7])
    out = [0] * 64
    for c in range(8):
        col = [tmp[c + 8 * k] for k in range(8)]
        for y in range(8):
            m = M[y]
            v = (m[0] * col[0] + m[1] * col[1] + m[2] * col[2] + m[3] * col[3]
                 + m[4] * col[4] + m[5] * col[5] + m[6] * col[6] + m[7] * col[7])
            v = int(round(v + 128))
            out[y * 8 + c] = 0 if v < 0 else 255 if v > 255 else v
    return out


def _optimal_huffman(freq):
    """ITU T.81 Annex K.2 code-length generation limited to 16 bits. Returns (bits[16], huffval)."""
    freq = list(freq) + [0] * (257 - len(freq))
    freq[256] = 1  # reserved so no real symbol gets an all-ones code
    codesize = [0] * 257
    others = [-1] * 257
    while True:
        c1 = -1
        v = None
        for i in range(257):
            if freq[i] and (v is None or freq[i] <= v):
                v = freq[i]
                c1 = i
        c2 = -1
        v = None
        for i in range(257):
            if freq[i] and i != c1 and (v is None or freq[i] <= v):
                v = freq[i]
                c2 = i
        if c2 < 0:
            break
        freq[c1] += freq[c2]
        freq[c2] = 0
        codesize[c1] += 1
        while others[c1] >= 0:
            c1 = others[c1]
            codesize[c1] += 1
        others[c1] = c2
        codesize[c2] += 1
        while others[c2] >= 0:
            c2 = others[c2]
            codesize[c2] += 1
    bits = [0] * 33
    for i in range(257):
        if codesize[i]:
            bits[codesize[i]] += 1
    i = 32
    while i > 16:
        while bits[i] > 0:
            j = i - 2
            while bits[j] == 0:
                j -= 1
            bits[i] -= 2
            bits[i - 1] += 1
            bits[j + 1] += 2
            bits[j] -= 1
        i -= 1
    while bits[i] == 0:
        i -= 1
    bits[i] -= 1
    huffval = [s for size in range(1, 33) for s in range(256) if codesize[s] == size]
    return bits[1:17], huffval


def _huff_codes(bits, huffval):
    codes = {}
    code = 0
    k = 0
    for length in range(1, 17):
        for _ in range(bits[length - 1]):
            codes[huffval[k]] = (code, length)
            code += 1
            k += 1
        code <<= 1
    return codes


def _marker(code: int, body: bytes) -> bytes:
    return bytes((0xFF, code)) + struct.pack(">H", len(body) + 2) + body


def encode_jpeg(width: int, height: int, rgb_planes, quality: int = 85):
    """Encode R/G/B planes (bytearrays) as baseline JFIF 4:2:0. Returns (jpeg_bytes, (R', G', B') recon planes)."""
    R, G, B = rgb_planes
    n = width * height
    Y = [0.0] * n
    Cb = [0.0] * n
    Cr = [0.0] * n
    for i in range(n):
        r = R[i]; g = G[i]; b = B[i]
        Y[i] = 0.299 * r + 0.587 * g + 0.114 * b - 128.0
        Cb[i] = -0.168735892 * r - 0.331264108 * g + 0.5 * b
        Cr[i] = 0.5 * r - 0.418687589 * g - 0.081312411 * b
    mcux = (width + 15) // 16
    mcuy = (height + 15) // 16
    qy = _scaled_qtable(STD_LUMA_Q, quality)
    qc = _scaled_qtable(STD_CHROMA_Q, quality)
    div_y = [qy[i] * AAN_SCALE[i >> 3] * AAN_SCALE[i & 7] * 8.0 for i in range(64)]
    div_c = [qc[i] * AAN_SCALE[i >> 3] * AAN_SCALE[i & 7] * 8.0 for i in range(64)]
    W1 = width - 1
    H1 = height - 1

    def luma_block(bx, by):
        blk = [0.0] * 64
        k = 0
        for yy in range(by, by + 8):
            row = (yy if yy <= H1 else H1) * width
            for xx in range(bx, bx + 8):
                blk[k] = Y[row + (xx if xx <= W1 else W1)]
                k += 1
        return blk

    def chroma_block(plane, mx, my):
        blk = [0.0] * 64
        k = 0
        for cy in range(8):
            y0 = my + cy * 2
            r0 = (y0 if y0 <= H1 else H1) * width
            r1 = (y0 + 1 if y0 + 1 <= H1 else H1) * width
            for cx in range(8):
                x0 = mx + cx * 2
                a = x0 if x0 <= W1 else W1
                b = x0 + 1 if x0 + 1 <= W1 else W1
                blk[k] = (plane[r0 + a] + plane[r0 + b] + plane[r1 + a] + plane[r1 + b]) * 0.25
                k += 1
        return blk

    # Pass 1: transform + quantize, record symbols; build reconstruction planes.
    rec_y = bytearray(mcux * 16 * mcuy * 16)
    rec_cb = bytearray(mcux * 8 * mcuy * 8)
    rec_cr = bytearray(mcux * 8 * mcuy * 8)
    ystride = mcux * 16
    cstride = mcux * 8
    stream = []  # (table, symbol, extra_value, extra_bits); table: 0 DCy 1 ACy 2 DCc 3 ACc
    freqs = [[0] * 257 for _ in range(4)]
    prev = [0, 0, 0]

    def emit_block(q, comp, dct_table, ac_table):
        diff = q[0] - prev[comp]
        prev[comp] = q[0]
        a = -diff if diff < 0 else diff
        size = a.bit_length()
        stream.append((dct_table, size, diff if diff >= 0 else diff + (1 << size) - 1, size))
        freqs[dct_table][size] += 1
        run = 0
        for k in range(1, 64):
            v = q[ZIGZAG[k]]
            if v == 0:
                run += 1
                continue
            while run > 15:
                stream.append((ac_table, 0xF0, 0, 0))
                freqs[ac_table][0xF0] += 1
                run -= 16
            a = -v if v < 0 else v
            size = a.bit_length()
            sym = (run << 4) | size
            stream.append((ac_table, sym, v if v >= 0 else v + (1 << size) - 1, size))
            freqs[ac_table][sym] += 1
            run = 0
        if run:
            stream.append((ac_table, 0x00, 0, 0))
            freqs[ac_table][0x00] += 1

    for my in range(mcuy):
        for mx in range(mcux):
            px = mx * 16
            py = my * 16
            for (ox, oy) in ((0, 0), (8, 0), (0, 8), (8, 8)):
                q = _fdct_quant(luma_block(px + ox, py + oy), div_y)
                emit_block(q, 0, 0, 1)
                rec = _idct(q, qy)
                for yy in range(8):
                    base = (py + oy + yy) * ystride + px + ox
                    rec_y[base:base + 8] = bytes(rec[yy * 8:yy * 8 + 8])
            for comp, plane, rp in ((1, Cb, rec_cb), (2, Cr, rec_cr)):
                blk = chroma_block(plane, px, py)
                q = _fdct_quant(blk, div_c)
                emit_block(q, comp, 2, 3)
                rec = _idct(q, qc)
                for yy in range(8):
                    base = (my * 8 + yy) * cstride + mx * 8
                    rp[base:base + 8] = bytes(rec[yy * 8:yy * 8 + 8])

    tables = [_optimal_huffman(f) for f in freqs]
    codes = [_huff_codes(b, v) for b, v in tables]
    out = bytearray()
    acc = 0
    nbits = 0
    for table, sym, extra, extra_bits in stream:
        code, length = codes[table][sym]
        acc = (acc << length) | code
        nbits += length
        if extra_bits:
            acc = (acc << extra_bits) | extra
            nbits += extra_bits
        while nbits >= 8:
            nbits -= 8
            byte = (acc >> nbits) & 0xFF
            out.append(byte)
            if byte == 0xFF:
                out.append(0)
        acc &= (1 << nbits) - 1
    if nbits:
        pad = 8 - nbits
        acc = (acc << pad) | ((1 << pad) - 1)
        byte = acc & 0xFF
        out.append(byte)
        if byte == 0xFF:
            out.append(0)

    parts = [b"\xff\xd8"]
    parts.append(_marker(0xE0, b"JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00"))
    parts.append(_marker(0xDB, bytes([0]) + bytes(qy[ZIGZAG[k]] for k in range(64))
                         + bytes([1]) + bytes(qc[ZIGZAG[k]] for k in range(64))))
    parts.append(_marker(0xC0, struct.pack(">BHHB", 8, height, width, 3)
                         + bytes([1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1])))
    dht = bytearray()
    for tc_th, (bits, vals) in zip((0x00, 0x10, 0x01, 0x11), tables):
        dht += bytes([tc_th]) + bytes(bits) + bytes(vals)
    parts.append(_marker(0xC4, bytes(dht)))
    parts.append(_marker(0xDA, bytes([3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0])))
    parts.append(bytes(out))
    parts.append(b"\xff\xd9")
    jpeg = b"".join(parts)

    # Reconstruct RGB (nearest chroma upsampling) for an honest encoder-side PSNR.
    r2 = bytearray(n)
    g2 = bytearray(n)
    b2 = bytearray(n)
    for yy in range(height):
        yrow = yy * ystride
        crow = (yy >> 1) * cstride
        for xx in range(width):
            yv = rec_y[yrow + xx]
            cb = rec_cb[crow + (xx >> 1)] - 128
            cr = rec_cr[crow + (xx >> 1)] - 128
            r = int(round(yv + 1.402 * cr))
            g = int(round(yv - 0.344136286 * cb - 0.714136286 * cr))
            b = int(round(yv + 1.772 * cb))
            i = yy * width + xx
            r2[i] = 0 if r < 0 else 255 if r > 255 else r
            g2[i] = 0 if g < 0 else 255 if g > 255 else g
            b2[i] = 0 if b < 0 else 255 if b > 255 else b
    return jpeg, (r2, g2, b2)


def bleed_rgb(width: int, height: int, rgba: bytearray, passes: int = 16):
    """Fill RGB under fully transparent pixels by frontier dilation, then a flat mean, so JPEG
    blocks that straddle the silhouette stay smooth (no ringing into visible edges)."""
    n = width * height
    R = bytearray(rgba[0::4])
    G = bytearray(rgba[1::4])
    B = bytearray(rgba[2::4])
    known = bytearray(1 if a else 0 for a in rgba[3::4])

    def neighbours(i):
        x = i % width
        if x > 0:
            yield i - 1
        if x < width - 1:
            yield i + 1
        if i >= width:
            yield i - width
        if i < n - width:
            yield i + width

    frontier = set()
    for i in range(n):
        if not known[i]:
            for j in neighbours(i):
                if known[j]:
                    frontier.add(i)
                    break
    last = []
    for _ in range(passes):
        if not frontier:
            break
        updates = []
        for i in frontier:
            sr = sg = sb = c = 0
            for j in neighbours(i):
                if known[j]:
                    sr += R[j]; sg += G[j]; sb += B[j]; c += 1
            if c:
                updates.append((i, sr // c, sg // c, sb // c))
        nxt = set()
        for i, r, g, b in updates:
            R[i] = r; G[i] = g; B[i] = b; known[i] = 1
        for i, _r, _g, _b in updates:
            for j in neighbours(i):
                if not known[j]:
                    nxt.add(j)
        last = updates
        frontier = nxt
    if last:
        mr = sum(u[1] for u in last) // len(last)
        mg = sum(u[2] for u in last) // len(last)
        mb = sum(u[3] for u in last) // len(last)
    else:
        mr = mg = mb = 0
    for i in range(n):
        if not known[i]:
            R[i] = mr; G[i] = mg; B[i] = mb
    return R, G, B


def encode_alpha_mask(width: int, height: int, rgba: bytearray) -> bytes:
    """PNG-8 whose palette entries are (0,0,0,alpha): decodes in GDI+ with A == mask value."""
    alphas = rgba[3::4]
    used = sorted(set(alphas))
    if used[0] != 0:
        used.insert(0, 0)
    lut = {a: i for i, a in enumerate(used)}
    indices = bytearray(lut[a] for a in alphas)
    palette = [(0, 0, 0, a) for a in used]
    return encode_png8(width, height, palette, indices)


def jpeg_alpha_psnr(rgba: bytearray, rec_planes) -> float:
    R2, G2, B2 = rec_planes
    se = 0.0
    n = len(R2)
    for i in range(n):
        o = i * 4
        a = rgba[o + 3]
        if not a:
            continue
        k = a / 255.0
        dr = (rgba[o] - R2[i]) * k
        dg = (rgba[o + 1] - G2[i]) * k
        db = (rgba[o + 2] - B2[i]) * k
        se += dr * dr + dg * dg + db * db
    mse = se / (n * 4.0)
    if mse <= 1e-12:
        return 99.0
    return 10.0 * math.log10(255.0 * 255.0 / mse)


# --------------------------------------------------------------------------------------------
# Pipeline
# --------------------------------------------------------------------------------------------
def tier_for(name: str, default: str) -> str:
    if default != "auto":
        return default
    lower = name.lower()
    if "titanium" in lower or "-s1-" in lower or "silver" in lower or "leica" in lower:
        # P4 r3-leica and P6 c1-silver are the free/neutral chassis; titanium is supporter.
        if "titanium" in lower or "-s1-" in lower:
            return "supporter"
        return "free"
    if "walnut" in lower or "coffee" in lower or "-g1-" in lower:
        return "coffee"
    if "obsidian" in lower or "founder" in lower or "-g2-" in lower:
        return "founder"
    return "free"


def output_name(group: dict, src: Path) -> str:
    stem = src.stem.replace("@2x", "-2x")
    if group["group"].startswith("b1-badge"):
        stem = stem.replace("-2x", "")
        return group["prefix"] + stem + "-2x.png"
    return group["prefix"] + stem + ".png"


def collect_sources(tasks_root: Path):
    items = []
    for group in GROUPS:
        files = sorted(glob.glob(str(tasks_root / group["glob"])))
        expected = EXPECTED_COUNTS[group["group"]]
        if len(files) != expected:
            raise SystemExit("source group %s: expected %d files, found %d" % (group["group"], expected, len(files)))
        for f in files:
            items.append((group, Path(f)))
    if len(items) != EXPECTED_TOTAL:
        raise SystemExit("expected %d runtime assets, found %d" % (EXPECTED_TOTAL, len(items)))
    return items


def corners_transparent_rgba(width: int, height: int, rgba: bytearray) -> bool:
    for x, y in ((0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1)):
        if rgba[(y * width + x) * 4 + 3] != 0:
            return False
    return True


def build(tasks_root: Path, out_dir: Path) -> dict:
    items = collect_sources(tasks_root)
    out_dir.mkdir(parents=True, exist_ok=True)
    for stale in list(out_dir.glob("*.png")) + list(out_dir.glob("*.jpg")):
        stale.unlink()
    assets = []
    t0 = time.time()
    for group, src in items:
        data = src.read_bytes()
        w, h, rgba = decode_png_rgba(data)
        if not corners_transparent_rgba(w, h, rgba):
            raise SystemExit("source %s has a non-transparent corner pixel" % src)
        palette, indices = quantize(w, h, rgba, group["colors"])
        png = encode_png8(w, h, palette, indices)
        # Round-trip the encoded bytes through the decoder to prove integrity.
        w2, h2, rgba2 = decode_png_rgba(png)
        if (w2, h2) != (w, h) or not corners_transparent_rgba(w2, h2, rgba2):
            raise SystemExit("round-trip failed for %s" % src)
        name = output_name(group, src)
        psnr = premultiplied_psnr(rgba, palette, indices)
        entry = {
            "file": name,
            "group": group["group"],
            "tier": tier_for(src.name, group["tier"]),
            "format": "png8-plte-trns",
            "width": w,
            "height": h,
            "paletteEntries": len(palette),
            "trnsEntries": sum(1 for p in palette if p[3] < 255),
            "source": src.name,
            "sourceSha256": hashlib.sha256(data).hexdigest(),
            "rawBytes": len(data),
            "quantizedBytes": len(png),
            "zipDeflatedBytes": zip_deflated_size(png),
            "sha256": hashlib.sha256(png).hexdigest(),
            "psnrPremultipliedDb": round(psnr, 2),
            "cornersAlphaZero": True,
        }
        chosen = "png8"
        if group.get("jpeg"):
            planes = bleed_rgb(w, h, rgba)
            jpg, rec = encode_jpeg(w, h, planes, JPEG_QUALITY)
            mask = encode_alpha_mask(w, h, rgba)
            wm, hm, mrgba = decode_png_rgba(mask)
            if (wm, hm) != (w, h) or mrgba[3::4] != rgba[3::4]:
                raise SystemExit("alpha mask round-trip failed for %s" % src)
            if jpg[:2] != b"\xff\xd8" or jpg[-2:] != b"\xff\xd9":
                raise SystemExit("JPEG framing failed for %s" % src)
            pair = len(jpg) + len(mask)
            jpsnr = jpeg_alpha_psnr(rgba, rec)
            entry["png8CandidateBytes"] = len(png)
            entry["png8CandidatePsnrDb"] = round(psnr, 2)
            entry["jpegCandidateBytes"] = pair
            entry["jpegCandidatePsnrDb"] = round(jpsnr, 2)
            if pair <= len(png) * JPEG_MIN_SAVING:
                chosen = "jpeg"
                stem = name[:-4]
                jname = stem + ".jpg"
                aname = stem + ".alpha.png"
                (out_dir / jname).write_bytes(jpg)
                (out_dir / aname).write_bytes(mask)
                entry.update({
                    "file": jname,
                    "alphaFile": aname,
                    "format": "jpeg-q%d-420+png8-alpha" % JPEG_QUALITY,
                    "paletteEntries": 0,
                    "trnsEntries": 0,
                    "rgbBytes": len(jpg),
                    "alphaBytes": len(mask),
                    "quantizedBytes": pair,
                    "zipDeflatedBytes": zip_deflated_size(jpg) + zip_deflated_size(mask),
                    "sha256": hashlib.sha256(jpg).hexdigest(),
                    "alphaSha256": hashlib.sha256(mask).hexdigest(),
                    "psnrPremultipliedDb": round(jpsnr, 2),
                })
        if chosen == "png8":
            (out_dir / name).write_bytes(png)
        assets.append(entry)
        log("%-44s %5dx%-4d %8d -> %7d B  %-6s psnr=%5.2f dB  (%.1fs)" % (
            entry["file"], w, h, len(data), entry["quantizedBytes"], chosen, entry["psnrPremultipliedDb"],
            time.time() - t0))
    return finalize(out_dir, assets)


def zip_payload_size(out_dir: Path, names) -> int:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for name in names:
            zf.write(out_dir / name, "assets/ui-v2/" + name)
    return len(buf.getvalue())


def asset_files(a: dict):
    files = [a["file"]]
    if a.get("alphaFile"):
        files.append(a["alphaFile"])
    return files


def finalize(out_dir: Path, assets: list) -> dict:
    totals = {
        "count": len(assets),
        "rawBytes": sum(a["rawBytes"] for a in assets),
        "quantizedBytes": sum(a["quantizedBytes"] for a in assets),
        "zipDeflatedBytes": sum(a["zipDeflatedBytes"] for a in assets),
    }
    totals["zipArchiveBytes"] = zip_payload_size(out_dir, [f for a in assets for f in asset_files(a)])
    totals["fileCount"] = sum(len(asset_files(a)) for a in assets)
    totals["png8Assets"] = sum(1 for a in assets if a["format"].startswith("png8"))
    totals["jpegAlphaAssets"] = sum(1 for a in assets if a.get("alphaFile"))
    totals["budgetBytes"] = UI_V2_BUDGET_BYTES
    totals["withinBudget"] = totals["quantizedBytes"] <= UI_V2_BUDGET_BYTES
    groups = {}
    for a in assets:
        g = groups.setdefault(a["group"], {"count": 0, "rawBytes": 0, "quantizedBytes": 0, "zipDeflatedBytes": 0})
        g["count"] += 1
        g["rawBytes"] += a["rawBytes"]
        g["quantizedBytes"] += a["quantizedBytes"]
        g["zipDeflatedBytes"] += a["zipDeflatedBytes"]
    manifest = {
        "schema": 1,
        "generator": "tools/prepare_v23_ui_assets.py",
        "format": "PNG-8 indexed (PLTE + tRNS) or baseline JPEG + PNG-8 alpha mask; GDI+ / .NET Framework 4.x native",
        "notes": [
            "No WebP: System.Drawing on .NET Framework 4.x cannot decode it.",
            "PNG-8 palette index 0 is fully transparent; all four corner pixels decode with alpha == 0.",
            "Quantizer: weighted median cut in premultiplied RGBA + Lloyd refinement, no dithering; "
            "sources with <= 255 unique colours (P7 voxel sheets) are encoded losslessly.",
            "JPEG pairs: '<stem>.jpg' is baseline JFIF YCbCr 4:2:0 (RGB under transparent pixels is "
            "edge-bled), '<stem>.alpha.png' is PNG-8 whose palette is (0,0,0,A) so GDI+ decodes A == mask. "
            "Compose at load time (ShellAssetCache.LoadJpegWithAlpha).",
            "psnrPremultipliedDb is measured over all pixels in premultiplied RGBA (JPEG: encoder-side "
            "reconstruction with nearest chroma upsampling; the alpha mask is lossless).",
            "tier is derived from the material in the file name (titanium/s1 = supporter, walnut/g1 = coffee, "
            "obsidian/g2 = founder, silver/leica = free); B1 = Titanium badge set; P7 = 'any' (entitlement "
            "is decided by the companion plugin, not by this pipeline).",
            "quantizedBytes = shipped bytes (PNG-8, or JPEG + alpha mask); zipDeflatedBytes = raw-deflate(9) size.",
        ],
        "totals": totals,
        "groups": groups,
        "assets": assets,
    }
    (out_dir / "manifest.json").write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    (out_dir / "BUDGET.md").write_text(render_budget(manifest), encoding="utf-8")
    return manifest


def _fmt(n: int) -> str:
    return "{:,}".format(n)


def render_budget(manifest: dict) -> str:
    t = manifest["totals"]
    lines = []
    lines.append("# assets/ui-v2 byte budget (v2.3 shared UI foundation)")
    lines.append("")
    lines.append("Generated by `tools/prepare_v23_ui_assets.py` (pure Python + `zlib`, no third-party packages). "
                 "Every file is natively decodable by `System.Drawing.Bitmap` on .NET Framework 4.x (no WebP):")
    lines.append("")
    lines.append("* **PNG-8** (`PLTE` + `tRNS`, 8-bit indexed): %d assets - B1 badges, B3 stamps, P7 voxel sheets "
                 "(P7 is lossless: <= 255 unique colours). Palette index 0 is fully transparent; all four corners "
                 "decode with `A == 0`." % t["png8Assets"])
    lines.append("* **JPEG Q%d 4:2:0 + PNG-8 alpha mask** (`<stem>.jpg` + `<stem>.alpha.png`): %d large photographic "
                 "shells (P1/P2/P4/P5/P6). The mask palette is `(0,0,0,A)`, so GDI+ decodes it with `A == mask` and "
                 "corners `A == 0`; `ShellAssetCache.LoadJpegWithAlpha` composes the pair into one 32bpp ARGB bitmap. "
                 "A pair is chosen only when it is <= %d%% of the PNG-8 candidate." % (
                     JPEG_QUALITY, t["jpegAlphaAssets"], int(JPEG_MIN_SAVING * 100)))
    lines.append("")
    lines.append("## Per-group summary")
    lines.append("")
    lines.append("| Group | Assets | Raw RGBA PNG (B) | Shipped (B) | Deflated in ZIP (B) | Shipped / raw |")
    lines.append("| --- | ---: | ---: | ---: | ---: | ---: |")
    for name, g in manifest["groups"].items():
        lines.append("| `%s` | %d | %s | %s | %s | %.1f%% |" % (
            name, g["count"], _fmt(g["rawBytes"]), _fmt(g["quantizedBytes"]), _fmt(g["zipDeflatedBytes"]),
            100.0 * g["quantizedBytes"] / g["rawBytes"]))
    lines.append("| **Total** | **%d** | **%s** | **%s** | **%s** | **%.1f%%** |" % (
        t["count"], _fmt(t["rawBytes"]), _fmt(t["quantizedBytes"]), _fmt(t["zipDeflatedBytes"]),
        100.0 * t["quantizedBytes"] / t["rawBytes"]))
    lines.append("")
    status = "within" if t["withinBudget"] else "OVER"
    png8_only = sum(a.get("png8CandidateBytes", a["quantizedBytes"]) for a in manifest["assets"])
    lines.append("* Target: `assets/ui-v2` footprint <= **%s B** -> actual **%s B** in %d files (%s budget, margin %s B)." % (
        _fmt(t["budgetBytes"]), _fmt(t["quantizedBytes"]), t["fileCount"], status,
        _fmt(t["budgetBytes"] - t["quantizedBytes"])))
    lines.append("* All-PNG-8 alternative (every asset indexed, full 2x size): **%s B** - %s B over budget, which is why the "
                 "large shells use JPEG + alpha instead of downscaling." % (_fmt(png8_only), _fmt(max(0, png8_only - t["budgetBytes"]))))
    lines.append("* Stand-alone ZIP of the %d files (deflate 9, incl. local headers + central directory): **%s B**." % (
        t["fileCount"], _fmt(t["zipArchiveBytes"])))
    lines.append("")
    lines.append("## Format decision for the large shells (PNG-8 candidate vs JPEG + alpha)")
    lines.append("")
    lines.append("PSNR is premultiplied RGBA over all pixels (JPEG: encoder-side reconstruction with nearest chroma "
                 "upsampling, a conservative estimate; GDI+ uses smoother upsampling). The JPEG path scores ~2-6 dB lower "
                 "PSNR on fine walnut grain but has no palette banding on metal gradients and keeps full 2x resolution "
                 "at ~25-35% of the PNG-8 bytes; visual check on a checkerboard showed clean silhouettes.")
    lines.append("")
    lines.append("| Asset | PNG-8 candidate (B) | PNG-8 PSNR (dB) | JPEG + alpha (B) | JPEG PSNR (dB) | Shipped |")
    lines.append("| --- | ---: | ---: | ---: | ---: | --- |")
    for a in manifest["assets"]:
        if "jpegCandidateBytes" not in a:
            continue
        lines.append("| `%s` | %s | %.2f | %s | %.2f | %s |" % (
            a["source"], _fmt(a["png8CandidateBytes"]), a["png8CandidatePsnrDb"], _fmt(a["jpegCandidateBytes"]),
            a["jpegCandidatePsnrDb"], "JPEG + alpha" if a.get("alphaFile") else "PNG-8"))
    lines.append("")
    lines.append("## Projected v2.3 release ZIP math")
    lines.append("")
    projected = BASELINE_V220_ZIP_BYTES + t["zipArchiveBytes"]
    headroom = PACKAGE_ZIP_LIMIT_BYTES - BASELINE_V220_ZIP_BYTES
    lines.append("| Line item | Bytes |")
    lines.append("| --- | ---: |")
    lines.append("| `scripts/Package.ps1` hard gate (`-ge 10485760` throws) | %s |" % _fmt(PACKAGE_ZIP_LIMIT_BYTES))
    lines.append("| Baseline: local v2.2.0 release ZIP (`E:\\AIArchive\\Paseo\\myfinder-atk-battery\\releases\\v2.2.0-local`) | %s |" % _fmt(BASELINE_V220_ZIP_BYTES))
    lines.append("| Headroom before v2.3 additions | %s |" % _fmt(headroom))
    lines.append("| + `assets/ui-v2` payload as shipped (loose files or embedded resources, already-deflated PNG) | %s |" % _fmt(t["zipArchiveBytes"]))
    lines.append("| **Projected v2.3 ZIP (no offsets)** | **%s** |" % _fmt(projected))
    lines.append("| Margin vs gate | %s |" % _fmt(PACKAGE_ZIP_LIMIT_BYTES - projected))
    lines.append("")
    if projected >= PACKAGE_ZIP_LIMIT_BYTES:
        lines.append("> **Gate risk:** shipping every ui-v2 asset on top of the unchanged v2.2.0 payload crosses the "
                     "10.0 MiB gate by %s B. The integrating lane must offset at least that much before "
                     "packaging. Candidate offsets (integrator decision, not done here): (a) retire the 22 legacy "
                     "`assets/companions/*.png` previews (1,264,674 B, embedded in `AtkMouseBattery.exe`) if the "
                     "P4/P5/P6/P7 shells supersede them, (b) drop the 5 plugin `assets/defaults/default-*.png` studio "
                     "renders (254,556 B) once the P4 chassis replace them, or (c) ship only the tiers/groups a build "
                     "actually renders. Already-compressed PNG/JPEG bytes barely re-deflate, so ZIP savings are close to "
                     "1:1 with file bytes removed." % _fmt(projected - PACKAGE_ZIP_LIMIT_BYTES + 1))
    else:
        lines.append("> The projected v2.3 ZIP stays under the 10.0 MiB gate without offsets.")
    lines.append("")
    lines.append("## Per-asset detail")
    lines.append("")
    lines.append("| File | Format | Tier | W x H | Palette | Raw (B) | Shipped (B) | ZIP deflated (B) | PSNR premul (dB) |")
    lines.append("| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |")
    for a in manifest["assets"]:
        fname = a["file"] + (" + " + a["alphaFile"] if a.get("alphaFile") else "")
        fmt_name = "JPEG+alpha" if a.get("alphaFile") else "PNG-8"
        lines.append("| `%s` | %s | %s | %dx%d | %s | %s | %s | %s | %.2f |" % (
            fname, fmt_name, a["tier"], a["width"], a["height"], a["paletteEntries"] or "-", _fmt(a["rawBytes"]),
            _fmt(a["quantizedBytes"]), _fmt(a["zipDeflatedBytes"]), a["psnrPremultipliedDb"]))
    lines.append("")
    return "\n".join(lines)


def verify(out_dir: Path) -> int:
    manifest = json.loads((out_dir / "manifest.json").read_text(encoding="utf-8"))
    errors = []
    names = set()
    for a in manifest["assets"]:
        path = out_dir / a["file"]
        names.update(asset_files(a))
        data = path.read_bytes()
        if hashlib.sha256(data).hexdigest() != a["sha256"]:
            errors.append("sha256 mismatch: " + a["file"])
        if a.get("alphaFile"):
            if data[:2] != b"\xff\xd8" or data[-2:] != b"\xff\xd9" or b"\xff\xc0" not in data:
                errors.append("not a baseline JPEG: " + a["file"])
            sof = data.index(b"\xff\xc0")
            jh, jw = struct.unpack(">HH", data[sof + 5:sof + 9])
            if (jw, jh) != (a["width"], a["height"]):
                errors.append("JPEG dimension mismatch: " + a["file"])
            mask = (out_dir / a["alphaFile"]).read_bytes()
            if hashlib.sha256(mask).hexdigest() != a["alphaSha256"]:
                errors.append("sha256 mismatch: " + a["alphaFile"])
            data = mask
        if data[25] != 3 or data[24] != 8:
            errors.append("not 8-bit indexed: " + a["file"])
        w, h, rgba = decode_png_rgba(data)
        if (w, h) != (a["width"], a["height"]):
            errors.append("dimension mismatch: " + a["file"])
        if not corners_transparent_rgba(w, h, rgba):
            errors.append("corner alpha != 0: " + a["file"])
    extra = sorted(p.name for p in list(out_dir.glob("*.png")) + list(out_dir.glob("*.jpg")) if p.name not in names)
    if extra:
        errors.append("unlisted files: " + ", ".join(extra))
    if len(manifest["assets"]) != EXPECTED_TOTAL:
        errors.append("expected %d assets, manifest lists %d" % (EXPECTED_TOTAL, len(manifest["assets"])))
    total = sum(a["quantizedBytes"] for a in manifest["assets"])
    for e in errors:
        log("VERIFY FAIL: " + e)
    log("VERIFY %s: %d assets, %s B (budget %s B)" % ("OK" if not errors else "FAILED", len(manifest["assets"]),
                                                     _fmt(total), _fmt(UI_V2_BUDGET_BYTES)))
    return 1 if errors else 0


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--tasks-root", default=str(DEFAULT_TASKS), help="Phase 1 task outputs root (read-only)")
    ap.add_argument("--out", default=str(DEFAULT_OUT), help="output directory (default assets/ui-v2)")
    ap.add_argument("--verify", action="store_true", help="verify existing outputs against manifest.json only")
    args = ap.parse_args(argv)
    out_dir = Path(args.out)
    if args.verify:
        return verify(out_dir)
    manifest = build(Path(args.tasks_root), out_dir)
    t = manifest["totals"]
    log("TOTAL %d assets: raw %s B -> shipped %s B (%d PNG-8, %d JPEG+alpha) -> zip-deflated %s B (zip archive %s B); budget %s B: %s" % (
        t["count"], _fmt(t["rawBytes"]), _fmt(t["quantizedBytes"]), t["png8Assets"], t["jpegAlphaAssets"],
        _fmt(t["zipDeflatedBytes"]),
        _fmt(t["zipArchiveBytes"]), _fmt(t["budgetBytes"]), "OK" if t["withinBudget"] else "OVER"))
    return verify(out_dir)


if __name__ == "__main__":
    raise SystemExit(main())
