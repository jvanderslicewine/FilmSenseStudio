using System.Globalization;
using System.Text;

namespace FilmSense.Sdk.Graphics;

/// <summary>
/// The parts of a TrueType font the SDK's drawings need: character → glyph, advance widths, line metrics and glyph
/// outlines (as SVG path data). Text is drawn as outlines so a drawing looks the same in every viewer, with no fonts
/// installed. No kerning or shaping (Latin text and numbers).
/// </summary>
internal sealed class TrueTypeFont
{
    private readonly byte[] _d;
    private readonly int _glyf, _loca, _hmtx, _numHMetrics, _numGlyphs;
    private readonly bool _longLoca;
    private readonly Dictionary<int, int> _cmap = new();
    private readonly Dictionary<int, string> _pathCache = new();

    /// <summary>Font units per em.</summary>
    public double UnitsPerEm { get; }
    /// <summary>
    /// Ascent, descent (positive) and line gap, in em, as Windows lays text out with them (FS Studio's model view, which
    /// the model picture follows, is laid out there): the OS/2 table's Windows ascent and descent, or its typographic
    /// values when the font asks for those to be used; the hhea values for a font without an OS/2 table.
    /// </summary>
    public double Ascent { get; }
    public double Descent { get; }
    public double LineGap { get; }

    public TrueTypeFont(byte[] data)
    {
        _d = data;
        int n = U16(4);
        var tables = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < n; i++)
            tables[Encoding.ASCII.GetString(data, 12 + 16 * i, 4)] = (int)U32(12 + 16 * i + 8);

        int head = tables["head"], hhea = tables["hhea"], maxp = tables["maxp"];
        UnitsPerEm = U16(head + 18);
        _longLoca = S16(head + 50) != 0;
        int hheaAscent = S16(hhea + 4), hheaDescent = -S16(hhea + 6), hheaGap = S16(hhea + 8);
        (int ascent, int descent, int gap) = (hheaAscent, hheaDescent, hheaGap);
        if (tables.TryGetValue("OS/2", out int os2))
        {
            const int UseTypoMetrics = 0x80;   // fsSelection bit 7
            if ((U16(os2 + 62) & UseTypoMetrics) != 0)
                (ascent, descent, gap) = (S16(os2 + 68), -S16(os2 + 70), S16(os2 + 72));
            else
            {
                // the Windows ascent and descent; of the hhea line gap, what they do not already take up
                int winAscent = U16(os2 + 74), winDescent = U16(os2 + 76);
                (ascent, descent, gap) = (winAscent, winDescent,
                    Math.Max(0, hheaGap - ((winAscent + winDescent) - (hheaAscent + hheaDescent))));
            }
        }

        Ascent = ascent / UnitsPerEm;
        Descent = descent / UnitsPerEm;
        LineGap = gap / UnitsPerEm;
        _numHMetrics = U16(hhea + 34);
        _numGlyphs = U16(maxp + 4);
        _hmtx = tables["hmtx"];
        _glyf = tables["glyf"];
        _loca = tables["loca"];
        ReadCmap(tables["cmap"]);
    }

    public static TrueTypeFont FromResource(string name)
    {
        var asm = typeof(TrueTypeFont).Assembly;
        string res = asm.GetManifestResourceNames().First(r => r.EndsWith(name, StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(res)!;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return new TrueTypeFont(ms.ToArray());
    }

    /// <summary>The glyph of a character (0 when the font has none).</summary>
    public int Glyph(int codePoint) => _cmap.TryGetValue(codePoint, out int g) ? g : 0;

    public bool Has(int codePoint) => Glyph(codePoint) != 0;

    /// <summary>Advance width of a glyph, in em.</summary>
    public double Advance(int glyph)
    {
        int i = Math.Min(glyph, _numHMetrics - 1);
        return U16(_hmtx + 4 * i) / UnitsPerEm;
    }

    /// <summary>The glyph outline in font units (y up), as SVG path data; empty for a blank glyph.</summary>
    public string OutlinePath(int glyph)
    {
        if (_pathCache.TryGetValue(glyph, out var cached)) return cached;
        var contours = new List<List<(double X, double Y, bool On)>>();
        AddGlyph(glyph, 1, 0, 0, 1, 0, 0, contours, 0);
        var sb = new StringBuilder();
        foreach (var c in contours) AppendContour(sb, c);
        return _pathCache[glyph] = sb.ToString();
    }

    // ---------------------------------------------------------------------------------------------------------------

    private void ReadCmap(int cmap)
    {
        int n = U16(cmap + 2);
        int best = -1, bestFormat = 0;
        for (int i = 0; i < n; i++)
        {
            int platform = U16(cmap + 4 + 8 * i), encoding = U16(cmap + 6 + 8 * i);
            int off = cmap + (int)U32(cmap + 8 + 8 * i);
            int format = U16(off);
            bool unicode = platform == 0 || (platform == 3 && (encoding == 1 || encoding == 10));
            if (!unicode) continue;
            if (format == 12 && bestFormat != 12) { best = off; bestFormat = 12; }
            else if (format == 4 && bestFormat == 0) { best = off; bestFormat = 4; }
        }
        if (best < 0) return;

        if (bestFormat == 12)
        {
            int groups = (int)U32(best + 12);
            for (int g = 0; g < groups; g++)
            {
                int o = best + 16 + 12 * g;
                uint start = U32(o), end = U32(o + 4), glyph = U32(o + 8);
                for (uint c = start; c <= end && c - start < 0x10000; c++) _cmap[(int)c] = (int)(glyph + (c - start));
            }
            return;
        }

        int segX2 = U16(best + 6);
        int ends = best + 14, starts = ends + segX2 + 2, deltas = starts + segX2, ranges = deltas + segX2;
        for (int s = 0; s < segX2 / 2; s++)
        {
            int end = U16(ends + 2 * s), start = U16(starts + 2 * s);
            short delta = S16(deltas + 2 * s);
            int rangeOffset = U16(ranges + 2 * s);
            for (int c = start; c <= end && c != 0xFFFF; c++)
            {
                int glyph;
                if (rangeOffset == 0) glyph = (c + delta) & 0xFFFF;
                else
                {
                    int addr = ranges + 2 * s + rangeOffset + 2 * (c - start);
                    glyph = U16(addr);
                    if (glyph != 0) glyph = (glyph + delta) & 0xFFFF;
                }
                if (glyph != 0) _cmap[c] = glyph;
            }
        }
    }

    private (int Start, int Length) GlyphRange(int glyph)
    {
        if (glyph < 0 || glyph >= _numGlyphs) return (0, 0);
        int a, b;
        if (_longLoca) { a = (int)U32(_loca + 4 * glyph); b = (int)U32(_loca + 4 * glyph + 4); }
        else { a = U16(_loca + 2 * glyph) * 2; b = U16(_loca + 2 * glyph + 2) * 2; }
        return (_glyf + a, b - a);
    }

    /// <summary>Adds the glyph's contours, transformed by (a b; c d) + (dx, dy).</summary>
    private void AddGlyph(int glyph, double a, double b, double c, double d, double dx, double dy,
        List<List<(double X, double Y, bool On)>> contours, int depth)
    {
        var (o, len) = GlyphRange(glyph);
        if (len <= 0 || depth > 8) return;
        int nContours = S16(o);
        if (nContours >= 0)
        {
            var endPts = new int[nContours];
            for (int i = 0; i < nContours; i++) endPts[i] = U16(o + 10 + 2 * i);
            int nPts = nContours == 0 ? 0 : endPts[^1] + 1;
            int p = o + 10 + 2 * nContours;
            p += 2 + U16(p);   // instructions
            var flags = new byte[nPts];
            for (int i = 0; i < nPts;)
            {
                byte f = _d[p++];
                flags[i++] = f;
                if ((f & 8) != 0)
                    for (int r = _d[p++]; r > 0 && i < nPts; r--) flags[i++] = f;
            }
            var xs = new int[nPts];
            var ys = new int[nPts];
            int v = 0;
            for (int i = 0; i < nPts; i++)
            {
                byte f = flags[i];
                if ((f & 2) != 0) { int dd = _d[p++]; v += (f & 16) != 0 ? dd : -dd; }
                else if ((f & 16) == 0) { v += S16(p); p += 2; }
                xs[i] = v;
            }
            v = 0;
            for (int i = 0; i < nPts; i++)
            {
                byte f = flags[i];
                if ((f & 4) != 0) { int dd = _d[p++]; v += (f & 32) != 0 ? dd : -dd; }
                else if ((f & 32) == 0) { v += S16(p); p += 2; }
                ys[i] = v;
            }
            int first = 0;
            foreach (int end in endPts)
            {
                var contour = new List<(double, double, bool)>();
                for (int i = first; i <= end; i++)
                    contour.Add((a * xs[i] + c * ys[i] + dx, b * xs[i] + d * ys[i] + dy, (flags[i] & 1) != 0));
                if (contour.Count > 0) contours.Add(contour);
                first = end + 1;
            }
            return;
        }

        // composite glyph
        int q = o + 10;
        while (true)
        {
            int flags = U16(q), component = U16(q + 2);
            q += 4;
            double e, f;
            if ((flags & 1) != 0) { e = S16(q); f = S16(q + 2); q += 4; }
            else { e = (sbyte)_d[q]; f = (sbyte)_d[q + 1]; q += 2; }
            double ca = 1, cb = 0, cc = 0, cd = 1;
            if ((flags & 8) != 0) { ca = cd = F2Dot14(q); q += 2; }
            else if ((flags & 0x40) != 0) { ca = F2Dot14(q); cd = F2Dot14(q + 2); q += 4; }
            else if ((flags & 0x80) != 0) { ca = F2Dot14(q); cb = F2Dot14(q + 2); cc = F2Dot14(q + 4); cd = F2Dot14(q + 6); q += 8; }
            if ((flags & 2) == 0) { e = 0; f = 0; }   // point matching: not used by these fonts
            // compose: outer ∘ component
            AddGlyph(component,
                a * ca + c * cb, b * ca + d * cb,
                a * cc + c * cd, b * cc + d * cd,
                a * e + c * f + dx, b * e + d * f + dy,
                contours, depth + 1);
            if ((flags & 0x20) == 0) break;
        }
    }

    private static void AppendContour(StringBuilder sb, List<(double X, double Y, bool On)> pts)
    {
        int n = pts.Count;
        if (n == 0) return;
        // start at an on-curve point (or the midpoint of two off-curve points)
        int s = pts.FindIndex(p => p.On);
        (double X, double Y) start;
        if (s < 0) { start = Mid(pts[0], pts[1 % n]); s = 0; }
        else start = (pts[s].X, pts[s].Y);
        sb.Append('M').Append(F(start.X)).Append(' ').Append(F(start.Y));

        (double X, double Y)? ctrl = null;
        for (int k = 1; k <= n; k++)
        {
            var p = pts[(s + k) % n];
            if (p.On)
            {
                if (ctrl is { } c) sb.Append('Q').Append(F(c.X)).Append(' ').Append(F(c.Y)).Append(' ').Append(F(p.X)).Append(' ').Append(F(p.Y));
                else sb.Append('L').Append(F(p.X)).Append(' ').Append(F(p.Y));
                ctrl = null;
            }
            else
            {
                if (ctrl is { } c)
                {
                    var m = Mid((c.X, c.Y, false), p);
                    sb.Append('Q').Append(F(c.X)).Append(' ').Append(F(c.Y)).Append(' ').Append(F(m.X)).Append(' ').Append(F(m.Y));
                }
                ctrl = (p.X, p.Y);
            }
        }
        if (ctrl is { } last)
            sb.Append('Q').Append(F(last.X)).Append(' ').Append(F(last.Y)).Append(' ').Append(F(start.X)).Append(' ').Append(F(start.Y));
        sb.Append('Z');
    }

    private static (double X, double Y) Mid((double X, double Y, bool On) a, (double X, double Y, bool On) b) =>
        ((a.X + b.X) / 2, (a.Y + b.Y) / 2);

    private static string F(double v) => Math.Round(v, 1).ToString(CultureInfo.InvariantCulture);

    private int U16(int o) => (_d[o] << 8) | _d[o + 1];
    private short S16(int o) => (short)((_d[o] << 8) | _d[o + 1]);
    private uint U32(int o) => (uint)((_d[o] << 24) | (_d[o + 1] << 16) | (_d[o + 2] << 8) | _d[o + 3]);
    private double F2Dot14(int o) => S16(o) / 16384.0;
}
