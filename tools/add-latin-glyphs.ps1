# Adds French and German letters to the Falk Pixel font, drawn on the same 100-unit grid. Run once per TTF; a font that has them is left alone.
param([Parameter(Mandatory)][string[]]$Font)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

public static class LatinGlyphs
{
    static ushort U16(byte[] b, int o) { return (ushort)(b[o] << 8 | b[o + 1]); }
    static short S16(byte[] b, int o) { return (short)U16(b, o); }
    static uint U32(byte[] b, int o) { return (uint)U16(b, o) << 16 | U16(b, o + 2); }
    static void P16(List<byte> l, int v) { l.Add((byte)(v >> 8)); l.Add((byte)v); }
    static void P32(List<byte> l, uint v) { P16(l, (int)(v >> 16)); P16(l, (int)(v & 0xFFFF)); }

    // Each contour of this font is one horizontal run of pixels: { x0, x1, y0, y1 }.
    static List<int[]> Runs(byte[] g)
    {
        var res = new List<int[]>();
        if (g.Length == 0) return res;
        int n = S16(g, 0); if (n < 0) throw new Exception("composite glyph");
        int points = U16(g, 10 + 2 * (n - 1)) + 1, p = 10 + 2 * n; p += 2 + U16(g, p);
        var flags = new List<byte>();
        while (flags.Count < points) { byte f = g[p++]; flags.Add(f); if ((f & 8) != 0) for (int r = g[p++]; r > 0; r--) flags.Add(f); }
        int[] xs = new int[points], ys = new int[points];
        for (int axis = 0; axis < 2; axis++)
        {
            int v = 0, small = axis == 0 ? 2 : 4, same = axis == 0 ? 16 : 32;
            for (int i = 0; i < points; i++)
            {
                if ((flags[i] & small) != 0) { int d = g[p++]; v += (flags[i] & same) != 0 ? d : -d; }
                else if ((flags[i] & same) == 0) { v += S16(g, p); p += 2; }
                (axis == 0 ? xs : ys)[i] = v;
            }
        }
        for (int c = 0, s = 0; c < n; c++)
        {
            int e = U16(g, 10 + 2 * c);
            if (e - s != 3) throw new Exception("not a rectangle");
            res.Add(new[] { xs.Skip(s).Take(4).Min(), xs.Skip(s).Take(4).Max(), ys.Skip(s).Take(4).Min(), ys.Skip(s).Take(4).Max() });
            s = e + 1;
        }
        return res;
    }

    static byte[] Build(List<int[]> runs)
    {
        var l = new List<byte>();
        P16(l, runs.Count); P16(l, runs.Min(r => r[0])); P16(l, runs.Min(r => r[2])); P16(l, runs.Max(r => r[1])); P16(l, runs.Max(r => r[3]));
        for (int i = 0; i < runs.Count; i++) P16(l, i * 4 + 3);
        P16(l, 0);
        for (int i = 0; i < runs.Count * 4; i++) l.Add(1);
        int at = 0;
        foreach (var r in runs) foreach (int x in new[] { r[0], r[0], r[1], r[1] }) { P16(l, x - at); at = x; }
        at = 0;
        foreach (var r in runs) foreach (int y in new[] { r[2], r[3], r[3], r[2] }) { P16(l, y - at); at = y; }
        while (l.Count % 4 != 0) l.Add(0);
        return l.ToArray();
    }

    /// <param name="bottom">grid row of the last line</param>
    static List<int[]> Draw(int bottom, int bold, params string[] rows)
    {
        var res = new List<int[]>();
        for (int i = 0; i < rows.Length; i++)
            for (int x = 0; x < rows[i].Length; x++)
            {
                if (rows[i][x] != '#') continue;
                int end = x; while (end < rows[i].Length && rows[i][end] == '#') end++;
                int y = (bottom + rows.Length - 1 - i) * 100;
                res.Add(new[] { x * 100, end * 100 + bold, y, y + 100 });
                x = end;
            }
        return res;
    }

    static readonly string[] Acute = { "...#.", "..#.." }, Grave = { ".#...", "..#.." }, Circumflex = { "..#..", ".#.#." }, Dieresis = { ".#.#." };

    public static string Add(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        var tables = new Dictionary<string, byte[]>();
        for (int i = 0; i < U16(b, 4); i++)
        {
            int o = 12 + 16 * i; tables[Encoding.ASCII.GetString(b, o, 4)] = b.Skip((int)U32(b, o + 8)).Take((int)U32(b, o + 12)).ToArray();
        }
        var map = new SortedDictionary<int, int>();
        byte[] cmap = tables["cmap"];
        for (int t = 0; t < U16(cmap, 2) && map.Count == 0; t++)
        {
            int o = (int)U32(cmap, 4 + 8 * t + 4);
            if (U16(cmap, o) != 4) continue;
            int seg = U16(cmap, o + 6) / 2;
            for (int s = 0; s < seg; s++)
            {
                int end = U16(cmap, o + 14 + 2 * s), start = U16(cmap, o + 16 + 2 * seg + 2 * s), delta = U16(cmap, o + 16 + 4 * seg + 2 * s), roff = o + 16 + 6 * seg + 2 * s, range = U16(cmap, roff);
                for (int c = start; c <= end && c != 0xFFFF; c++)
                {
                    int g = range == 0 ? c + delta & 0xFFFF : U16(cmap, roff + range + 2 * (c - start));
                    if (g != 0) map[c] = range == 0 ? g : g + delta & 0xFFFF;
                }
            }
        }
        if (map.Count == 0) throw new Exception("no format 4 cmap");
        if (map.ContainsKey(0xE9)) return "already has the letters";

        int count = U16(tables["maxp"], 4), metrics = U16(tables["hhea"], 34);
        bool wide = U16(tables["head"], 50) == 1;
        var glyphs = new List<byte[]>(); var adv = new List<int[]>();
        for (int g = 0; g < count; g++)
        {
            byte[] loca = tables["loca"];
            int from = wide ? (int)U32(loca, 4 * g) : 2 * U16(loca, 2 * g), to = wide ? (int)U32(loca, 4 * g + 4) : 2 * U16(loca, 2 * g + 2);
            glyphs.Add(tables["glyf"].Skip(from).Take(to - from).ToArray());
            int m = Math.Min(g, metrics - 1);
            adv.Add(new int[] { U16(tables["hmtx"], 4 * m), g < metrics ? S16(tables["hmtx"], 4 * g + 2) : S16(tables["hmtx"], 4 * metrics + 2 * (g - metrics)) });
        }
        int bold = Runs(glyphs[map['i']])[0][1] - 100;
        Action<int, List<int[]>, int> put = (code, runs, width) => { map[code] = glyphs.Count; glyphs.Add(Build(runs)); adv.Add(new[] { width, runs.Min(r => r[0]) }); };
        // Capitals lose one row, so that a two-row accent still fits into the line; the dots of a dieresis need only one row.
        Action<int, char, string[]> accent = (code, letter, mark) =>
        {
            var runs = Runs(glyphs[map[letter]]);
            bool upper = char.IsUpper(letter);
            if (upper && mark.Length == 2)
                runs = runs.Where(r => r[2] != 500).Select(r => r[2] > 500 ? new[] { r[0], r[1], r[2] - 100, r[3] - 100 } : r).ToList();
            runs.AddRange(Draw(upper ? mark.Length == 2 ? 7 : 8 : 6, bold, mark));
            put(code, runs, adv[map[letter]][0]);
        };
        foreach (var p in new[] { "a\u00E0\u00E2\u00E4", "e\u00E8\u00EA\u00EB\u00E9", "o-\u00F4\u00F6", "u\u00F9\u00FB\u00FC", "A\u00C0\u00C2\u00C4", "E\u00C8\u00CA\u00CB\u00C9", "O-\u00D4\u00D6", "U\u00D9\u00DB\u00DC" })
            for (int i = 1; i < p.Length; i++) if (p[i] != '-') accent(p[i], p[0], new[] { Grave, Circumflex, Dieresis, Acute }[i - 1]);
        int w = 100, five = adv[map['e']][0];
        put(0xEE, Draw(0, bold, ".#.", "#.#", "...", ".#.", ".#.", ".#.", ".#.", ".#."), five - 2 * w);
        put(0xEF, Draw(0, bold, "#.#", "...", ".#.", ".#.", ".#.", ".#.", ".#."), five - 2 * w);
        put(0xCE, Draw(0, bold, ".#.", "#.#", "...", "###", ".#.", ".#.", ".#.", ".#.", "###").Where(r => r[3] <= 900).ToList(), five - 2 * w);
        put(0xCF, Draw(0, bold, "#.#", "...", "###", ".#.", ".#.", ".#.", ".#.", ".#.", "###"), five - 2 * w);
        foreach (var c in new[] { new[] { 0xE7, 'c' }, new[] { 0xC7, 'C' } })
        {
            var runs = Runs(glyphs[map[c[1]]]); runs.AddRange(Draw(-2, bold, "..#..", ".#...")); put(c[0], runs, five);
        }
        put(0x153, Draw(0, bold, ".###.###.", "#...#...#", "#...#####", "#...#....", ".###.####"), five + 4 * w);
        put(0x152, Draw(0, bold, ".########", "#...#....", "#...#....", "#...####.", "#...#....", "#...#....", ".########"), five + 4 * w);
        var sharp = Draw(0, bold, ".###.", "#...#", "#..#.", "#.##.", "#...#", "#...#", "#.##.");
        put(0xDF, sharp, five); put(0x1E9E, sharp, five);

        List<byte> glyf = new List<byte>(), loc = new List<byte>(), hm = new List<byte>();
        for (int g = 0; g < glyphs.Count; g++) { P32(loc, (uint)glyf.Count); glyf.AddRange(glyphs[g]); while (glyf.Count % 4 != 0) glyf.Add(0); P16(hm, adv[g][0]); P16(hm, adv[g][1]); }
        P32(loc, (uint)glyf.Count);
        tables["glyf"] = glyf.ToArray(); tables["loca"] = loc.ToArray(); tables["hmtx"] = hm.ToArray();
        Action<string, int, int> set = (t, o, v) => { tables[t][o] = (byte)(v >> 8); tables[t][o + 1] = (byte)v; };
        set("maxp", 4, glyphs.Count); set("hhea", 34, glyphs.Count); set("head", 50, 1);
        set("maxp", 8, Math.Max((int)U16(tables["maxp"], 8), glyphs.Max(g => g.Length == 0 ? 0 : (int)S16(g, 0))));
        set("maxp", 6, Math.Max((int)U16(tables["maxp"], 6), 4 * U16(tables["maxp"], 8)));
        var real = glyphs.Where(g => g.Length > 0).ToList();
        set("head", 36, real.Min(g => S16(g, 2))); set("head", 38, real.Min(g => S16(g, 4))); set("head", 40, real.Max(g => S16(g, 6))); set("head", 42, real.Max(g => S16(g, 8)));
        set("hhea", 10, adv.Max(a => a[0]));

        // One segment per character: simple, and this font is small.
        var chars = map.ToList(); int n = chars.Count + 1, log = (int)Math.Floor(Math.Log(n, 2)), search = 2 << log;
        var sub = new List<byte>(); P16(sub, 4); P16(sub, 16 + 8 * n); P16(sub, 0); P16(sub, 2 * n); P16(sub, search); P16(sub, log); P16(sub, 2 * n - search);
        foreach (var c in chars) P16(sub, c.Key); P16(sub, 0xFFFF); P16(sub, 0);
        foreach (var c in chars) P16(sub, c.Key); P16(sub, 0xFFFF);
        foreach (var c in chars) P16(sub, c.Value - c.Key); P16(sub, 1);
        for (int i = 0; i < n; i++) P16(sub, 0);
        var cm = new List<byte>(); P16(cm, 0); P16(cm, 2); P16(cm, 0); P16(cm, 3); P32(cm, 20); P16(cm, 3); P16(cm, 1); P32(cm, 20); cm.AddRange(sub);
        tables["cmap"] = cm.ToArray();

        for (int i = 8; i < 12; i++) tables["head"][i] = 0;
        var names = tables.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();
        int tl = (int)Math.Floor(Math.Log(names.Count, 2)), ts = 16 << tl;
        List<byte> head = new List<byte>(), body = new List<byte>(); P32(head, 0x00010000); P16(head, names.Count); P16(head, ts); P16(head, tl); P16(head, 16 * names.Count - ts);
        int start0 = 12 + 16 * names.Count, headAt = 0;
        foreach (string t in names)
        {
            if (t == "head") headAt = start0 + body.Count;
            head.AddRange(Encoding.ASCII.GetBytes(t)); P32(head, Sum(tables[t])); P32(head, (uint)(start0 + body.Count)); P32(head, (uint)tables[t].Length);
            body.AddRange(tables[t]); while (body.Count % 4 != 0) body.Add(0);
        }
        byte[] all = head.Concat(body).ToArray(); uint adj = unchecked(0xB1B0AFBA - Sum(all));
        for (int i = 0; i < 4; i++) all[headAt + 8 + i] = (byte)(adj >> 24 - 8 * i);
        File.WriteAllBytes(path, all);
        return "glyphs " + count + " -> " + glyphs.Count;
    }

    static uint Sum(byte[] d) { uint s = 0; unchecked { for (int i = 0; i < d.Length; i++) s += (uint)d[i] << 24 - 8 * (i % 4); } return s; }
}
'@
foreach ($f in $Font) { '{0}: {1}' -f (Split-Path $f -Leaf), [LatinGlyphs]::Add((Resolve-Path $f).Path) }
