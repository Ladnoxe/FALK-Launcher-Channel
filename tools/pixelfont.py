"""Generates the launcher's own pixel font (Latin + Cyrillic), regular and bold. No dependencies.
Usage: python tools/pixelfont.py src/Launcher/Assets

A glyph is a list of rows from the top; a row is a number whose bits are pixels. Row 0 is the cap height, the baseline
lies under row 6, rows 7-8 hang below it. (width, rows) sets the width, a third item shifts the first row up.
One pixel is 1/10 em, so sizes 10, 20, 30, 40 land exactly on screen pixels."""
import struct, sys

G = {
 "A": [14,17,17,31,17,17,17], "B": [30,17,17,30,17,17,30], "C": [14,17,16,16,16,17,14], "D": [30,17,17,17,17,17,30], "E": [31,16,16,30,16,16,31],
 "F": [31,16,16,30,16,16,16], "G": [14,17,16,23,17,17,14], "H": [17,17,17,31,17,17,17], "I": (3,[7,2,2,2,2,2,7]), "J": [1,1,1,1,1,17,14],
 "K": [17,18,20,24,20,18,17], "L": [16,16,16,16,16,16,31], "M": [17,27,21,21,17,17,17], "N": [17,25,25,21,19,19,17], "O": [14,17,17,17,17,17,14],
 "P": [30,17,17,30,16,16,16], "Q": [14,17,17,17,21,18,13], "R": [30,17,17,30,20,18,17], "S": [15,16,16,14,1,1,30], "T": [31,4,4,4,4,4,4],
 "U": [17,17,17,17,17,17,14], "V": [17,17,17,17,17,10,4], "W": [17,17,17,21,21,21,10], "X": [17,17,10,4,10,17,17], "Y": [17,17,10,4,4,4,4], "Z": [31,1,2,4,8,16,31],
 "a": [0,0,14,1,15,17,15], "b": [16,16,30,17,17,17,30], "c": [0,0,14,17,16,17,14], "d": [1,1,15,17,17,17,15], "e": [0,0,14,17,31,16,14],
 "f": (4,[3,4,14,4,4,4,4]), "g": [0,0,15,17,17,17,15,1,14], "h": [16,16,30,17,17,17,17], "i": (1,[1,0,1,1,1,1,1]), "j": (3,[1,0,1,1,1,1,1,5,2]),
 "k": (4,[8,8,9,10,12,10,9]), "l": (2,[2,2,2,2,2,2,1]), "m": [0,0,26,21,21,21,21], "n": [0,0,30,17,17,17,17], "o": [0,0,14,17,17,17,14],
 "p": [0,0,30,17,17,17,30,16,16], "q": [0,0,15,17,17,17,15,1,1], "r": (4,[0,0,11,12,8,8,8]), "s": [0,0,15,16,14,1,30], "t": (3,[2,2,7,2,2,2,1]),
 "u": [0,0,17,17,17,17,15], "v": [0,0,17,17,17,10,4], "w": [0,0,17,17,21,21,10], "x": [0,0,17,10,4,10,17], "y": [0,0,17,17,17,17,15,1,14], "z": [0,0,31,2,4,8,31],
 "0": [14,17,19,21,25,17,14], "1": (3,[2,6,2,2,2,2,7]), "2": [14,17,1,6,8,16,31], "3": [14,17,1,6,1,17,14], "4": [2,6,10,18,31,2,2],
 "5": [31,16,30,1,1,17,14], "6": [14,16,16,30,17,17,14], "7": [31,1,2,2,4,4,4], "8": [14,17,17,14,17,17,14], "9": [14,17,17,15,1,1,14],
 "Б": [31,16,16,30,17,17,30], "Г": [31,16,16,16,16,16,16], "Д": [6,10,10,10,10,10,31,17], "Ё": (5,[10,0,31,16,16,30,16,16,31],2), "Ж": [21,21,14,4,14,21,21],
 "З": [30,1,1,14,1,1,30], "И": [17,17,19,21,25,17,17], "Й": (5,[14,0,17,17,19,21,25,17,17],2), "Л": [7,9,9,9,9,9,17], "П": [31,17,17,17,17,17,17],
 "У": [17,17,17,15,1,1,14], "Ф": [4,14,21,21,21,14,4], "Ц": [18,18,18,18,18,18,31,1], "Ч": [17,17,17,15,1,1,1], "Ш": [21,21,21,21,21,21,31],
 "Щ": (6,[42,42,42,42,42,42,63,1]), "Ъ": (6,[48,16,16,30,17,17,30]), "Ы": (7,[65,65,65,121,69,69,121]), "Ь": [16,16,16,30,17,17,30], "Э": [14,17,1,7,1,17,14],
 "Ю": (7,[78,81,81,113,81,81,78]), "Я": [15,17,17,15,5,9,17],
 "б": [15,16,30,17,17,17,14], "в": [0,0,30,17,30,17,30], "г": (4,[0,0,15,8,8,8,8]), "д": [0,0,6,10,10,10,31,17], "ё": [10,0,14,17,31,16,14],
 "ж": [0,0,21,21,14,21,21], "з": [0,0,30,1,14,1,30], "и": [0,0,17,19,21,25,17], "й": [14,0,17,19,21,25,17], "к": (4,[0,0,9,10,12,10,9]),
 "л": [0,0,7,9,9,9,17], "м": [0,0,17,27,21,17,17], "н": [0,0,17,17,31,17,17], "п": [0,0,31,17,17,17,17], "т": [0,0,31,4,4,4,4],
 "ф": [4,4,14,21,21,21,14,4,4], "ц": [0,0,18,18,18,18,31,1], "ч": [0,0,17,17,15,1,1], "ш": [0,0,21,21,21,21,31], "щ": (6,[0,0,42,42,42,42,63,1]),
 "ъ": (6,[0,0,48,16,30,17,30]), "ы": (7,[0,0,65,65,121,69,121]), "ь": [0,0,16,16,30,17,30], "э": [0,0,30,1,15,1,30], "ю": (7,[0,0,78,81,113,81,78]), "я": [0,0,15,17,15,9,17],
 " ": (3,[]), ".": (1,[0,0,0,0,0,0,1]), ",": (2,[0,0,0,0,0,1,1,2]), ":": (1,[0,0,1,0,0,0,1]), ";": (2,[0,0,1,0,0,1,1,2]), "!": (1,[1,1,1,1,1,0,1]),
 "?": [14,17,1,6,4,0,4], "-": (4,[0,0,0,15]), "–": [0,0,0,31], "—": (7,[0,0,0,127]), "+": [0,4,4,31,4,4], "=": [0,0,31,0,31], "_": [0,0,0,0,0,0,0,31],
 "/": [1,1,2,4,8,16,16], "\\": [16,16,8,4,2,1,1], "|": (1,[1,1,1,1,1,1,1]), "(": (3,[1,2,4,4,4,2,1]), ")": (3,[4,2,1,1,1,2,4]), "[": (3,[7,4,4,4,4,4,7]),
 "]": (3,[7,1,1,1,1,1,7]), "{": (3,[3,2,2,4,2,2,3]), "}": (3,[6,2,2,1,2,2,6]), "<": (4,[0,1,2,4,2,1]), ">": (4,[0,8,4,2,4,8]), "«": (6,[0,0,9,18,36,18,9]),
 "»": (6,[0,0,36,18,9,18,36]), "\"": (3,[5,5]), "'": (1,[1,1]), "’": (1,[1,1]), "%": [24,25,2,4,8,19,3], "*": [0,21,14,31,14,21], "#": [10,10,31,10,31,10,10],
 "&": [12,18,20,8,21,18,13], "@": [14,17,23,21,23,16,14], "~": [0,0,8,21,2], "^": [4,10,17], "`": (2,[2,1]), "$": [4,15,20,14,5,30,4], "§": [14,16,14,17,14,1,14],
 "•": (2,[0,0,0,3,3]), "·": (1,[0,0,0,1]), "…": (5,[0,0,0,0,0,0,21]), "→": (7,[0,4,2,127,2,4]), "№": (8,[136,136,206,170,154,142,136]), "\u00a0": (3,[]),
}
for lat, cyr in zip("ABEKMHOPCTXaeopcyx", "АВЕКМНОРСТХаеорсух"): G[cyr] = G[lat]
P, EM, ASC, DESC = 100, 1000, 900, 300

def contours(rows, w, up, extra):
    """One rectangle per horizontal run of pixels, clockwise."""
    out = []
    for r, bits in enumerate(rows):
        top, x = (7 + up - r) * P, 0
        while x < w:
            if bits >> (w - 1 - x) & 1:
                x0 = x
                while x < w and bits >> (w - 1 - x) & 1: x += 1
                out.append((x0 * P, top - P, x * P + extra, top))
            x += 1
    return out

def glyph(rects):
    if not rects: return b"", (0, 0, 0, 0)
    box = (min(r[0] for r in rects), min(r[1] for r in rects), max(r[2] for r in rects), max(r[3] for r in rects))
    pts = [p for a, b, c, d in rects for p in ((a, b), (a, d), (c, d), (c, b))]
    data = struct.pack(">hhhhh", len(rects), *box) + b"".join(struct.pack(">H", 4 * i + 3) for i in range(len(rects))) + struct.pack(">H", 0) + b"\x01" * len(pts)
    for axis in (0, 1):
        prev = 0
        for p in pts: data += struct.pack(">h", p[axis] - prev); prev = p[axis]
    return data + b"\0" * (-len(data) % 4), box

def build(bold):
    extra = P // 2 if bold else 0
    chars = sorted(G)
    glyphs = [glyph([(0, 0, 400, 700)])] ; adv = [500]
    for c in chars:
        g = G[c]; w, rows, up = (5, g, 0) if isinstance(g, list) else (*g, 0)[:3]
        glyphs.append(glyph(contours(rows, w, up, extra))); adv.append((w + 1) * P + extra)
    n = len(glyphs)
    loca, glyf = [0], b""
    for d, _ in glyphs: glyf += d; loca.append(len(glyf))
    boxes = [b for _, b in glyphs]
    box = (0, min(b[1] for b in boxes), max(b[2] for b in boxes), max(b[3] for b in boxes))
    segs = [(ord(c), i + 1) for i, c in enumerate(chars)]
    ends = [s[0] for s in segs] + [0xFFFF]; deltas = [(g - u) & 0xFFFF for u, g in segs] + [1]
    k = len(ends); sr = 1
    while sr * 2 <= k: sr *= 2
    sub = struct.pack(">HHHHHHH", 4, 16 + 8 * k, 0, 2 * k, 2 * sr, sr.bit_length() - 1, 2 * k - 2 * sr)
    sub += struct.pack(f">{k}H", *ends) + b"\0\0" + struct.pack(f">{k}H", *ends) + struct.pack(f">{k}H", *deltas) + b"\0\0" * k
    style, weight = ("Bold", 700) if bold else ("Regular", 400)
    names = {1: "Falk Pixel", 2: style, 3: "FalkPixel-" + style, 4: "Falk Pixel " + style, 5: "Version 1.0", 6: "FalkPixel-" + style}
    recs, strs = b"", b""
    for i, s in names.items():
        e = s.encode("utf-16-be"); recs += struct.pack(">HHHHHH", 3, 1, 0x409, i, len(e), len(strs)); strs += e
    tables = {
        b"OS/2": struct.pack(">HhHHHhhhhhhhhhhh10sIIII4sHHHhhhHHIIhhHHH", 4, 550, weight, 5, 0, 600, 600, 0, 0, 600, 600, 0, 300, P, 350, 0, b"\0" * 10, 0x203, 0, 0, 0,
                             b"FALK", 0x20 if bold else 0x40, min(ends), 0xFFFD, ASC, -DESC, 0, ASC, DESC, 5, 0, 500, 700, 0, 32, 1),
        b"cmap": struct.pack(">HHHHI", 0, 1, 3, 1, 12) + sub,
        b"glyf": glyf,
        b"head": struct.pack(">IIIIHHqqhhhhHHhhh", 0x10000, 0x10000, 0, 0x5F0F3CF5, 3, EM, 3800000000, 3800000000, *box, int(bold), 10, 2, 1, 0),
        b"hhea": struct.pack(">IhhhHhhhhhhhhhhhH", 0x10000, ASC, -DESC, 0, max(adv), 0, 0, box[2], 1, 0, 0, 0, 0, 0, 0, 0, n),
        b"hmtx": b"".join(struct.pack(">Hh", a, b[0]) for a, b in zip(adv, boxes)),
        b"loca": struct.pack(f">{n + 1}I", *loca),
        b"maxp": struct.pack(">IHHHHHHHHHHHHHH", 0x10000, n, 120, 30, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0),
        b"name": struct.pack(">HHH", 0, len(names), 6 + 12 * len(names)) + recs + strs,
        b"post": struct.pack(">IIhhIIIII", 0x30000, 0, -200, 100, 0, 0, 0, 0, 0),
    }
    checksum = lambda d: sum(struct.unpack(f">{(len(d) + 3) // 4}I", d + b"\0" * (-len(d) % 4))) & 0xFFFFFFFF
    t = len(tables); s2 = 1
    while s2 * 2 <= t: s2 *= 2
    head = struct.pack(">IHHHH", 0x10000, t, s2 * 16, s2.bit_length() - 1, t * 16 - s2 * 16)
    off, body = 12 + 16 * t, b""
    for tag in sorted(tables):
        d = tables[tag]; head += struct.pack(">4sIII", tag, checksum(d), off + len(body), len(d)); body += d + b"\0" * (-len(d) % 4)
    font = bytearray(head + body)
    at = next(struct.unpack(">I", font[12 + 16 * i + 8:12 + 16 * i + 12])[0] for i in range(t) if font[12 + 16 * i:16 + 16 * i] == b"head")
    font[at + 8:at + 12] = struct.pack(">I", (0xB1B0AFBA - checksum(bytes(font))) & 0xFFFFFFFF)
    return bytes(font)

if __name__ == "__main__":
    for bold, name in ((False, "FalkPixel.ttf"), (True, "FalkPixel-Bold.ttf")):
        open(f"{sys.argv[1]}/{name}", "wb").write(build(bold))
    print(len(G), "characters")
