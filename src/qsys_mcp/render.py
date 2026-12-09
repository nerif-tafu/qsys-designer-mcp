"""Draw one schematic page of a read-back design as a PNG, without opening Designer.

Blocks are drawn at their saved positions and sizes, inputs on the left edge and outputs on the
right, wires as right-angle runs and Signal Names as tags at their pins. Pin positions are spread
evenly down each edge, so they approximate Designer's; the layout, crossings and clutter are what
the picture is for.
"""

from __future__ import annotations

import io
import os
import textwrap

from PIL import Image, ImageDraw, ImageFont

BG = (30, 31, 34)
GRID = (40, 41, 45)
WIRE = (205, 205, 205)
SIGNAL = (120, 200, 255)
TEXT = (235, 235, 235)
GROUP = (110, 110, 120)

# fill colours by what a block is, close to Designer's palette
INVENTORY = (120, 112, 10)       # I/O and inventory placeables
PROCESS = (12, 54, 84)           # mixers, gain, routers, filters
CANCEL = (100, 16, 34)           # AEC, NFC
CONTROL = (20, 80, 60)           # scripts and control components

_CANCEL = ("acoustic_echo_canceler", "feedback_canceler", "microphone_beamformer")
_CONTROL = ("device_controller", "control_script", "custom_controls", "control_router", "usb_telephony",
            "scriptable_controls", "snapshot")
_INVENTORY = ("io_", "usb_", "soft_dante", "generic_camera", "onvif_camera", "core_status", "serial_port",
              "aes67", "gpio")


def _font(size: int):
    for name in ("segoeui.ttf", "arial.ttf", "DejaVuSans.ttf"):
        for folder in (os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts"), "/usr/share/fonts/truetype/dejavu"):
            p = os.path.join(folder, name)
            if os.path.isfile(p):
                return ImageFont.truetype(p, size)
    return ImageFont.load_default()


def _fill(cls: str) -> tuple:
    if cls.startswith(_CANCEL):
        return CANCEL
    if cls.startswith(_CONTROL):
        return CONTROL
    if cls.startswith(_INVENTORY):
        return INVENTORY
    return PROCESS


def _pin_xy(c: dict, direction: str, index: int) -> tuple[float, float]:
    pins = [p for p in c["pins"] if p["dir"] == direction]
    n = max(len(pins), 1)
    h = c.get("h") or max(40, 12 * n + 16)
    top = c["y"] + 14                       # Designer keeps the first pin clear of the title
    span = max(h - 20, 12 * n)
    y = top + span * (index - 0.5) / n
    x = c["x"] if direction == "in" else c["x"] + (c.get("w") or 100)
    return x, y


def render_page(design: dict, page: str, scale: float = 1.0, margin: int = 40) -> bytes:
    comps = [c for c in design["components"] if c.get("page") == page]
    graphics = [g for g in design.get("graphics", []) if g.get("page") == page]
    if not comps and not graphics:
        raise ValueError(f"page {page!r} has nothing on it; pages: {design.get('pages')}")
    by_name = {c["name"]: c for c in comps}

    boxes = [(c["x"], c["y"], c["x"] + (c.get("w") or 100), c["y"] + (c.get("h") or 60)) for c in comps]
    boxes += [(g["x"], g["y"], g["x"] + (g.get("w") or 100), g["y"] + (g.get("h") or 20)) for g in graphics]
    x0 = min(b[0] for b in boxes) - margin - 120     # room for signal tags on the left
    y0 = min(b[1] for b in boxes) - margin
    x1 = max(b[2] for b in boxes) + margin + 120
    y1 = max(b[3] for b in boxes) + margin
    W, H = int((x1 - x0) * scale), int((y1 - y0) * scale)
    img = Image.new("RGB", (W, H), BG)
    d = ImageDraw.Draw(img)
    f_label, f_small = _font(max(9, int(12 * scale))), _font(max(8, int(10 * scale)))

    def T(x, y):
        return (x - x0) * scale, (y - y0) * scale

    for gx in range(int(x0 // 50) * 50, int(x1), 50):
        d.line([T(gx, y0), T(gx, y1)], fill=GRID)
    for gy in range(int(y0 // 50) * 50, int(y1), 50):
        d.line([T(x0, gy), T(x1, gy)], fill=GRID)

    for g in graphics:
        a, b = T(g["x"], g["y"]), T(g["x"] + (g.get("w") or 100), g["y"] + (g.get("h") or 20))
        if g["type"] == "GroupBox":
            d.rectangle([a, b], outline=GROUP, width=max(1, int(2 * scale)))
            if g.get("text"):
                d.text((a[0] + 6, a[1] + 4), g["text"], fill=TEXT, font=f_label)
        elif g.get("text"):
            d.multiline_text(a, g["text"], fill=TEXT, font=f_label)

    def endpoint(ref: str):
        name, direction, idx = ref.rsplit(".", 2)
        c = by_name.get(name)
        if c is None:
            return None
        return _pin_xy(c, direction, int(idx))

    for a, b in design.get("wires", []):
        pa, pb = endpoint(a), endpoint(b)
        if not pa or not pb:
            continue
        mid = (pa[0] + pb[0]) / 2 if pb[0] > pa[0] + 20 else pa[0] + 20
        pts = [pa, (mid, pa[1]), (mid, pb[1]), pb] if pb[0] > pa[0] + 20 else \
              [pa, (pa[0] + 20, pa[1]), (pa[0] + 20, (pa[1] + pb[1]) / 2), (pb[0] - 20, (pa[1] + pb[1]) / 2),
               (pb[0] - 20, pb[1]), pb]
        d.line([T(*p) for p in pts], fill=WIRE, width=max(1, int(scale)))

    for c in comps:
        x, y, w, h = c["x"], c["y"], c.get("w") or 100, c.get("h") or 60
        d.rectangle([T(x, y), T(x + w, y + h)], fill=_fill(c["class"]), outline=(200, 200, 200))
        label = (c.get("label") or c["name"]).replace("\x1d", "")
        chars = max(8, int(w / 6.5))
        lines = textwrap.wrap(label, chars)[: max(1, int(h / 13))]
        ty = y + 3
        for line in lines:
            tw = d.textlength(line, font=f_label) / scale
            d.text(T(x + (w - tw) / 2, ty), line, fill=TEXT, font=f_label)
            ty += 13
        for p in c["pins"]:
            px, py = _pin_xy(c, p["dir"], p["index"])
            r = 3 * scale
            cx, cy = T(px, py)
            d.ellipse([cx - r, cy - r, cx + r, cy + r], outline=TEXT, fill=BG)
            if p.get("signal"):
                tag = p["signal"]
                tw = d.textlength(tag, font=f_small)
                if p["dir"] == "out":
                    d.text((cx + 6, cy - 6 * scale), tag, fill=SIGNAL, font=f_small)
                else:
                    d.text((cx - 6 - tw, cy - 6 * scale), tag, fill=SIGNAL, font=f_small)

    buf = io.BytesIO()
    img.save(buf, format="PNG")
    return buf.getvalue()
