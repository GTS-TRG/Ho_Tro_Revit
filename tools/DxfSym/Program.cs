using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// DxfSym: flattens DXF block definitions into simple 2D primitives.
//   catalog <dxf> <outDir>                 -> PNG contact sheets of all used blocks (for picking symbols)
//   spec <dxf> <mapping.tsv> <out.txt>     -> symbols.txt for the Revit add-in
// mapping.tsv: symbolName <TAB> blockName <TAB> wallSide(none|top|bottom|left|right) <TAB> sizeMm
static class Program
{
    static CultureInfo IC = CultureInfo.InvariantCulture;
    class Ent { public string T; public List<(int c, string v)> G = new(); public string S(int c) => G.FirstOrDefault(g => g.c == c).v; public double D(int c, double d = 0) { var v = S(c); return v == null ? d : double.Parse(v.Trim(), IC); } public IEnumerable<string> All(int c) => G.Where(g => g.c == c).Select(g => g.v); }
    class Blk { public string Name; public double Bx, By; public List<Ent> Ents = new(); }
    // primitives in world coords: L x1 y1 x2 y2 | A cx cy r a0 a1 (deg ccw) | F poly (filled) | T x y h wf text
    class Prim { public string K; public double[] V; public string Text; public List<(double x, double y)> Poly; }
    record struct M(double a, double b, double c, double d, double tx, double ty)
    {
        public (double, double) Ap(double x, double y) => (a * x + c * y + tx, b * x + d * y + ty);
        public M Mul(M o) => new(a * o.a + c * o.b, b * o.a + d * o.b, a * o.c + c * o.d, b * o.c + d * o.d, a * o.tx + c * o.ty + tx, b * o.tx + d * o.ty + ty);
        public double Det => a * d - b * c;
        public double Sx => Math.Sqrt(a * a + b * b);
        public double RotDeg => Math.Atan2(b, a) * 180 / Math.PI;
    }

    static Dictionary<string, Blk> blocks = new();
    static List<Ent> model = new();
    static Dictionary<string, int> modelCount = new();

    static void Load(string dxf)
    {
        var L = File.ReadAllLines(dxf, Encoding.UTF8);
        string section = null; Blk cur = null; Ent e = null;
        void close()
        {
            if (e == null) return;
            if (e.T == "BLOCK") { cur = new Blk { Name = e.S(2), Bx = e.D(10), By = e.D(20) }; blocks[cur.Name] = cur; }
            else if (e.T == "ENDBLK") cur = null;
            else if (section == "BLOCKS" && cur != null) cur.Ents.Add(e);
            else if (section == "ENTITIES") model.Add(e);
        }
        for (int i = 0; i + 1 < L.Length; i += 2)
        {
            int c = int.Parse(L[i].Trim()); string v = L[i + 1];
            if (c == 0) { close(); e = new Ent { T = v.Trim() }; if (e.T == "ENDSEC") section = null; continue; }
            if (e != null && e.T == "SECTION" && c == 2) section = v.Trim();
            e?.G.Add((c, v));
        }
        close();
        foreach (var m in model.Where(x => x.T == "INSERT")) { var n = m.S(2); modelCount[n] = modelCount.GetValueOrDefault(n) + 1; }
    }

    static string CleanText(string s)
    {
        if (s == null) return "";
        s = Regex.Replace(s, @"\\[A-Za-z][^;\\]*;", ""); // \fArial|b0; \H0.7x; \C1; \W0.7;
        s = s.Replace("\\P", " ").Replace("{", "").Replace("}", "").Replace("%%U", "").Replace("%%u", "").Replace("%%C", "Ø").Replace("%%c", "Ø").Replace("%%D", "°");
        return s.Trim();
    }

    static void Flatten(Blk b, M m, List<Prim> outp, int depth = 0)
    {
        if (depth > 6) return;
        var bm = m.Mul(new M(1, 0, 0, 1, -b.Bx, -b.By));
        foreach (var e in b.Ents) FlattenEnt(e, bm, outp, depth);
    }

    static void AddArc(List<Prim> o, M m, double cx, double cy, double r, double a0, double a1)
    {
        if (Math.Abs(m.Det - m.Sx * m.Sx) > 1e-6 * Math.Max(1, m.Sx * m.Sx) && Math.Abs(m.Det + m.Sx * m.Sx) > 1e-6 * Math.Max(1, m.Sx * m.Sx))
        { // non-uniform: polyline
            if (a1 < a0) a1 += 360; int n = Math.Max(8, (int)((a1 - a0) / 10));
            var pts = Enumerable.Range(0, n + 1).Select(k => { double a = (a0 + (a1 - a0) * k / n) * Math.PI / 180; return m.Ap(cx + r * Math.Cos(a), cy + r * Math.Sin(a)); }).ToList();
            for (int k = 0; k < n; k++) o.Add(new Prim { K = "L", V = new[] { pts[k].Item1, pts[k].Item2, pts[k + 1].Item1, pts[k + 1].Item2 } });
            return;
        }
        var (ncx, ncy) = m.Ap(cx, cy); double rot = m.RotDeg;
        if (m.Det > 0) o.Add(new Prim { K = "A", V = new[] { ncx, ncy, r * m.Sx, a0 + rot, a1 + rot } });
        else
        { // mirrored: angles reflect, direction reverses
            double b0 = rot - a1, b1 = rot - a0;
            o.Add(new Prim { K = "A", V = new[] { ncx, ncy, r * m.Sx, b0, b1 } });
        }
    }

    static List<(double x, double y)> BulgePoly(List<(double x, double y, double b)> v, bool closed)
    {
        var r = new List<(double, double)>();
        int n = v.Count, segs = closed ? n : n - 1;
        for (int i = 0; i < segs; i++)
        {
            var p = v[i]; var q = v[(i + 1) % n]; r.Add((p.x, p.y));
            if (Math.Abs(p.b) > 1e-9)
            {
                double th = 4 * Math.Atan(p.b); int k = Math.Max(4, (int)(Math.Abs(th) * 180 / Math.PI / 10));
                double dx = q.x - p.x, dy = q.y - p.y, chord = Math.Sqrt(dx * dx + dy * dy), rad = chord / (2 * Math.Sin(th / 2));
                double mx = (p.x + q.x) / 2, my = (p.y + q.y) / 2, h = rad * Math.Cos(th / 2);
                double cx = mx - h * dy / chord, cy = my + h * dx / chord;
                double a0 = Math.Atan2(p.y - cy, p.x - cx);
                for (int j = 1; j < k; j++) { double a = a0 + th * j / k; r.Add((cx + Math.Abs(rad) * Math.Cos(a) * Math.Sign(rad) * Math.Sign(rad), cy + Math.Abs(rad) * Math.Sin(a))); }
            }
        }
        if (!closed) r.Add((v[n - 1].x, v[n - 1].y));
        return r;
    }

    static void FlattenEnt(Ent e, M m, List<Prim> o, int depth)
    {
        switch (e.T)
        {
            case "LINE": { var (a, b) = m.Ap(e.D(10), e.D(20)); var (c, d) = m.Ap(e.D(11), e.D(21)); o.Add(new Prim { K = "L", V = new[] { a, b, c, d } }); break; }
            case "CIRCLE": AddArc(o, m, e.D(10), e.D(20), e.D(40), 0, 360); break;
            case "ARC": AddArc(o, m, e.D(10), e.D(20), e.D(40), e.D(50), e.D(51)); break;
            case "ELLIPSE":
                {
                    double cx = e.D(10), cy = e.D(20), mx = e.D(11), my = e.D(21), ratio = e.D(40), p0 = e.D(41), p1 = e.D(42, 2 * Math.PI);
                    if (p1 < p0) p1 += 2 * Math.PI; int n = Math.Max(12, (int)((p1 - p0) / (Math.PI / 24)));
                    var pts = Enumerable.Range(0, n + 1).Select(k => { double t = p0 + (p1 - p0) * k / n; double x = cx + mx * Math.Cos(t) - my * ratio * Math.Sin(t), y = cy + my * Math.Cos(t) + mx * ratio * Math.Sin(t); return m.Ap(x, y); }).ToList();
                    for (int k = 0; k < n; k++) o.Add(new Prim { K = "L", V = new[] { pts[k].Item1, pts[k].Item2, pts[k + 1].Item1, pts[k + 1].Item2 } });
                    break;
                }
            case "LWPOLYLINE":
                {
                    var xs = e.All(10).Select(s => double.Parse(s.Trim(), IC)).ToList(); var ys = e.All(20).Select(s => double.Parse(s.Trim(), IC)).ToList();
                    // bulges follow their vertex: walk the group list
                    var v = new List<(double x, double y, double b)>(); double? cx = null;
                    foreach (var (c, s) in e.G) { if (c == 10) { if (cx != null) { } cx = double.Parse(s.Trim(), IC); } else if (c == 20) v.Add((cx.Value, double.Parse(s.Trim(), IC), 0)); else if (c == 42 && v.Count > 0) v[^1] = (v[^1].x, v[^1].y, double.Parse(s.Trim(), IC)); }
                    if (v.Count < 2) break;
                    bool closed = (((int)e.D(70)) & 1) == 1; double w = e.D(43);
                    var pts = BulgePoly(v, closed).Select(p => m.Ap(p.x, p.y)).ToList();
                    if (w > 0 && v.Count == 2)
                    { // thick 2-point polyline -> filled bar
                        var (a, b) = pts[0]; var (c2, d) = pts[^1]; double dx = c2 - a, dy = d - b, len = Math.Sqrt(dx * dx + dy * dy); double hw = w * m.Sx / 2, nx = -dy / len * hw, ny = dx / len * hw;
                        o.Add(new Prim { K = "F", Poly = new() { (a + nx, b + ny), (c2 + nx, d + ny), (c2 - nx, d - ny), (a - nx, b - ny) } });
                        break;
                    }
                    // straight segments -> lines, bulge segments -> true arcs (no faceting)
                    int segs = closed ? v.Count : v.Count - 1;
                    for (int k = 0; k < segs; k++)
                    {
                        var p = v[k]; var q = v[(k + 1) % v.Count];
                        if (Math.Abs(p.b) < 1e-9)
                        {
                            var (ax, ay) = m.Ap(p.x, p.y); var (bx, by) = m.Ap(q.x, q.y);
                            o.Add(new Prim { K = "L", V = new[] { ax, ay, bx, by } });
                            continue;
                        }
                        double dx = q.x - p.x, dy = q.y - p.y, L = Math.Sqrt(dx * dx + dy * dy); if (L < 1e-12) continue;
                        double nx = -dy / L, ny = dx / L, f = (1 - p.b * p.b) / (4 * p.b) * L;
                        double cx2 = (p.x + q.x) / 2 + nx * f, cy2 = (p.y + q.y) / 2 + ny * f;
                        double r = Math.Sqrt((p.x - cx2) * (p.x - cx2) + (p.y - cy2) * (p.y - cy2));
                        double a0 = Math.Atan2(p.y - cy2, p.x - cx2) * 180 / Math.PI, a1 = Math.Atan2(q.y - cy2, q.x - cx2) * 180 / Math.PI;
                        if (p.b > 0) AddArc(o, m, cx2, cy2, r, a0, a1); else AddArc(o, m, cx2, cy2, r, a1, a0);
                    }
                    break;
                }
            case "SOLID":
                {
                    var p = new[] { m.Ap(e.D(10), e.D(20)), m.Ap(e.D(11), e.D(21)), m.Ap(e.D(13), e.D(23)), m.Ap(e.D(12), e.D(22)) };
                    o.Add(new Prim { K = "F", Poly = p.Select(q => (q.Item1, q.Item2)).ToList() }); break;
                }
            case "HATCH":
                {
                    if (e.S(70)?.Trim() != "1") break; // solid fill only
                    // parse boundary paths
                    var g = e.G; int i = g.FindIndex(x => x.c == 91); if (i < 0) break;
                    int paths = int.Parse(g[i].v.Trim()); i++;
                    for (int pth = 0; pth < paths && i < g.Count; pth++)
                    {
                        while (i < g.Count && g[i].c != 92) i++; if (i >= g.Count) break;
                        int flag = int.Parse(g[i].v.Trim()); i++;
                        var poly = new List<(double x, double y)>();
                        if ((flag & 2) != 0)
                        {
                            bool hasB = false; int nv = 0;
                            while (i < g.Count && g[i].c != 93) { if (g[i].c == 72) hasB = g[i].v.Trim() == "1"; i++; }
                            nv = int.Parse(g[i].v.Trim()); i++;
                            var v = new List<(double x, double y, double b)>();
                            while (v.Count < nv && i < g.Count)
                            {
                                if (g[i].c == 10) { double x = double.Parse(g[i].v.Trim(), IC), y = double.Parse(g[i + 1].v.Trim(), IC); i += 2; double bb = 0; if (hasB && i < g.Count && g[i].c == 42) { bb = double.Parse(g[i].v.Trim(), IC); i++; } v.Add((x, y, bb)); }
                                else i++;
                            }
                            poly = BulgePoly(v, true);
                        }
                        else
                        {
                            while (i < g.Count && g[i].c != 93) i++; int ne = int.Parse(g[i].v.Trim()); i++;
                            for (int k = 0; k < ne && i < g.Count; k++)
                            {
                                while (i < g.Count && g[i].c != 72) i++; int et = int.Parse(g[i].v.Trim()); i++;
                                double Gd(int code) { while (g[i].c != code) i++; var r = double.Parse(g[i].v.Trim(), IC); i++; return r; }
                                if (et == 1) { double x1 = Gd(10), y1 = Gd(20), x2 = Gd(11), y2 = Gd(21); poly.Add((x1, y1)); }
                                else if (et == 2)
                                {
                                    double cx = Gd(10), cy = Gd(20), r = Gd(40), a0 = Gd(50), a1 = Gd(51); bool ccw = Gd(73) != 0;
                                    if (!ccw) { a0 = -a0; a1 = -a1; }
                                    if (a1 < a0) a1 += 360; int n = Math.Max(6, (int)((a1 - a0) / 10));
                                    for (int j = 0; j < n; j++) { double a = (a0 + (a1 - a0) * j / n) * Math.PI / 180; poly.Add((cx + r * Math.Cos(a), cy + r * Math.Sin(a))); }
                                }
                                else break;
                            }
                        }
                        if (poly.Count >= 3) o.Add(new Prim { K = "F", Poly = poly.Select(p => m.Ap(p.x, p.y)).Select(q => (q.Item1, q.Item2)).ToList() });
                    }
                    break;
                }
            case "TEXT":
                {
                    string t = CleanText(e.S(1)); if (t.Length == 0) break;
                    double h = e.D(40), wf = e.D(41, 1); int ha = (int)e.D(72), va = (int)e.D(73);
                    double x = e.D(10), y = e.D(20);
                    double w = t.Length * h * 0.75 * wf;
                    if (ha != 0 || va != 0) { x = e.D(11); y = e.D(21); }
                    double cx = ha switch { 0 => x + w / 2, 1 or 4 => x, 2 => x - w / 2, _ => x }, cy = va switch { 0 or 1 => y + h / 2, 2 => y, 3 => y - h / 2, _ => y + h / 2 };
                    if (ha == 4) cy = y;
                    var (px, py) = m.Ap(cx, cy);
                    o.Add(new Prim { K = "T", V = new[] { px, py, h * m.Sx, wf }, Text = t }); break;
                }
            case "MTEXT":
                {
                    string t = CleanText(string.Concat(e.All(3)) + e.S(1)); if (t.Length == 0) break;
                    double h = e.D(40), x = e.D(10), y = e.D(20); int at = (int)e.D(71, 1);
                    double w = t.Length * h * 0.75;
                    double cx = ((at - 1) % 3) switch { 0 => x + w / 2, 1 => x, _ => x - w / 2 }, cy = ((at - 1) / 3) switch { 0 => y - h / 2, 1 => y, _ => y + h / 2 };
                    var (px, py) = m.Ap(cx, cy);
                    o.Add(new Prim { K = "T", V = new[] { px, py, h * m.Sx, 1 }, Text = t }); break;
                }
            case "INSERT":
                {
                    var name = e.S(2); if (!blocks.TryGetValue(name, out var nb)) break;
                    double sx = e.D(41, 1), sy = e.D(42, 1), rot = e.D(50) * Math.PI / 180;
                    var im = new M(Math.Cos(rot) * sx, Math.Sin(rot) * sx, -Math.Sin(rot) * sy, Math.Cos(rot) * sy, e.D(10), e.D(20));
                    Flatten(nb, m.Mul(im), o, depth + 1);
                    break;
                }
        }
    }

    static (double x0, double y0, double x1, double y1) Bounds(List<Prim> ps)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        void P(double x, double y) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        foreach (var p in ps)
        {
            if (p.K == "L") { P(p.V[0], p.V[1]); P(p.V[2], p.V[3]); }
            else if (p.K == "A")
            {
                double a0 = p.V[3], a1 = p.V[4]; if (a1 < a0) a1 += 360;
                for (double a = a0; a <= a1 + 1e-9; a += Math.Max(1, (a1 - a0) / 36)) P(p.V[0] + p.V[2] * Math.Cos(a * Math.PI / 180), p.V[1] + p.V[2] * Math.Sin(a * Math.PI / 180));
            }
            else if (p.K == "F") foreach (var q in p.Poly) P(q.x, q.y);
            else if (p.K == "T") { double w = p.Text.Length * p.V[2] * 0.6 * p.V[3]; P(p.V[0] - w / 2, p.V[1] - p.V[2] / 2); P(p.V[0] + w / 2, p.V[1] + p.V[2] / 2); }
        }
        return (x0, y0, x1, y1);
    }

    static List<Prim> Get(string name) { var o = new List<Prim>(); Flatten(blocks[name], new M(1, 0, 0, 1, 0, 0), o); return o; }

    static void DrawTile(DrawingContext dc, List<Prim> ps, Rect r, string label)
    {
        dc.DrawRectangle(Brushes.White, new Pen(Brushes.LightGray, 1), r);
        var ft = new FormattedText(label, IC, FlowDirection.LeftToRight, new Typeface("Arial"), 11, Brushes.Blue, 1.0) { MaxTextWidth = r.Width - 4 };
        dc.DrawText(ft, new Point(r.X + 2, r.Y + 2));
        if (ps.Count == 0) return;
        var (x0, y0, x1, y1) = Bounds(ps); double w = Math.Max(x1 - x0, 1e-6), h = Math.Max(y1 - y0, 1e-6);
        var area = new Rect(r.X + 10, r.Y + 34, r.Width - 20, r.Height - 44);
        double k = Math.Min(area.Width / w, area.Height / h);
        Point T(double x, double y) => new(area.X + (area.Width - w * k) / 2 + (x - x0) * k, area.Y + (area.Height - h * k) / 2 + (y1 - y) * k);
        var pen = new Pen(Brushes.Black, 1);
        foreach (var p in ps)
        {
            if (p.K == "L") dc.DrawLine(pen, T(p.V[0], p.V[1]), T(p.V[2], p.V[3]));
            else if (p.K == "A")
            {
                double a0 = p.V[3], a1 = p.V[4]; if (a1 < a0) a1 += 360; int n = Math.Max(8, (int)((a1 - a0) / 6));
                for (int i = 0; i < n; i++) { double a = (a0 + (a1 - a0) * i / n) * Math.PI / 180, b = (a0 + (a1 - a0) * (i + 1) / n) * Math.PI / 180; dc.DrawLine(pen, T(p.V[0] + p.V[2] * Math.Cos(a), p.V[1] + p.V[2] * Math.Sin(a)), T(p.V[0] + p.V[2] * Math.Cos(b), p.V[1] + p.V[2] * Math.Sin(b))); }
            }
            else if (p.K == "F")
            {
                var g = new StreamGeometry(); using (var c = g.Open()) { c.BeginFigure(T(p.Poly[0].x, p.Poly[0].y), true, true); c.PolyLineTo(p.Poly.Skip(1).Select(q => T(q.x, q.y)).ToList(), true, false); }
                dc.DrawGeometry(Brushes.Black, null, g);
            }
            else if (p.K == "T")
            {
                double fh = Math.Max(4, p.V[2] * k);
                var t = new FormattedText(p.Text, IC, FlowDirection.LeftToRight, new Typeface("Arial"), fh, Brushes.DarkRed, 1.0);
                var c = T(p.V[0], p.V[1]); dc.DrawText(t, new Point(c.X - t.Width / 2, c.Y - t.Height / 2));
            }
        }
        // base point
        var bp = T(0, 0); if (area.Contains(bp)) dc.DrawEllipse(Brushes.Red, null, bp, 2.5, 2.5);
    }

    static void SavePng(DrawingVisual dv, int w, int h, string path)
    {
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); bmp.Render(dv);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp)); using var fs = File.Create(path); enc.Save(fs);
    }

    [STAThread]
    static void Main(string[] a)
    {
        Load(a[1]);
        if (a[0] == "legend")
        {
            // every symbol inserted in model space + the text written to its right (legend description)
            Directory.CreateDirectory(a[2]);
            var texts = new List<(double x, double y, string t)>();
            foreach (var e in model.Where(x => x.T == "TEXT" || x.T == "MTEXT"))
            {
                var tx = CleanText(e.T == "MTEXT" ? string.Concat(e.All(3)) + e.S(1) : e.S(1)); if (tx.Length == 0) continue;
                texts.Add((e.D(10), e.D(20), tx));
            }
            var rows = new List<(string blk, double x, double y, double s, string desc, List<Prim> ps)>();
            foreach (var e in model.Where(x => x.T == "INSERT"))
            {
                var n = e.S(2); if (!blocks.ContainsKey(n) || n.StartsWith("*")) continue;
                var ps = new List<Prim>(); try { FlattenEnt(e, new M(1, 0, 0, 1, 0, 0), ps, 0); } catch { continue; }
                if (ps.Count == 0) continue;
                var (x0, y0, x1, y1) = Bounds(ps); double S = Math.Max(x1 - x0, y1 - y0); if (S <= 0) continue;
                double cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
                var near = texts.Where(t => t.x > x1 && t.x - x1 < 30 * S && Math.Abs(t.y - cy) < 1.2 * S).OrderBy(t => Math.Round((t.x - x1) / S)).ThenByDescending(t => t.y).Take(3).Select(t => t.t);
                rows.Add((n, cx, cy, S, string.Join(" | ", near), ps));
            }
            var sb = new StringBuilder();
            foreach (var r in rows.OrderByDescending(r => r.y).ThenBy(r => r.x)) sb.AppendLine(string.Format(IC, "{0}\t{1:0}\t{2:0}\t{3:0.##}\t{4}", r.blk, r.x, r.y, r.s, r.desc));
            File.WriteAllText(Path.Combine(a[2], "legend.tsv"), sb.ToString(), Encoding.UTF8);
            // contact sheet in drawing order
            var list = rows.OrderByDescending(r => r.y).ThenBy(r => r.x).ToList();
            int cols = 6, tw = 260, th = 220, per = 30, page = 0;
            for (int s = 0; s < list.Count; s += per, page++)
            {
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, cols * tw, (per / cols) * th));
                    for (int i = 0; i < per && s + i < list.Count; i++)
                    {
                        var r = list[s + i];
                        DrawTile(dc, r.ps, new Rect((i % cols) * tw, (i / cols) * th, tw, th), $"#{s + i} {r.blk}\n{(r.desc.Length > 90 ? r.desc.Substring(0, 90) : r.desc)}");
                    }
                }
                SavePng(dv, cols * tw, (per / cols) * th, Path.Combine(a[2], $"legend_{page:00}.png"));
            }
            Console.WriteLine($"{rows.Count} symbol inserts, {page} pages");
        }
        else if (a[0] == "catalog")
        {
            Directory.CreateDirectory(a[2]);
            var names = blocks.Keys.Where(n => !n.StartsWith("*") && (modelCount.GetValueOrDefault(n) > 0) && blocks[n].Ents.Count > 0 && blocks[n].Ents.Count < 700).OrderBy(n => n).ToList();
            int cols = 7, rows = 5, tw = 220, th = 200, page = 0;
            for (int s = 0; s < names.Count; s += cols * rows, page++)
            {
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, cols * tw, rows * th));
                    for (int i = 0; i < cols * rows && s + i < names.Count; i++)
                    {
                        var n = names[s + i]; List<Prim> ps; try { ps = Get(n); } catch { ps = new(); }
                        DrawTile(dc, ps, new Rect((i % cols) * tw, (i / cols) * th, tw, th), $"{s + i}: {n} (x{modelCount.GetValueOrDefault(n)})");
                    }
                }
                SavePng(dv, cols * tw, rows * th, Path.Combine(a[2], $"catalog_{page:00}.png"));
            }
            Console.WriteLine($"{names.Count} blocks, {page} pages");
        }
        else if (a[0] == "spec")
        {
            var sb = new StringBuilder();
            sb.AppendLine("# generated by DxfSym from " + Path.GetFileName(a[1]));
            sb.AppendLine("# XFORM tx ty rotDeg scale : p' = Rot(rotDeg) * (p + (tx,ty)) * scale   (paper mm)");
            var preview = new List<(string, List<Prim>)>();
            foreach (var line in File.ReadAllLines(a[2], Encoding.UTF8).Where(l => l.Trim().Length > 0 && !l.StartsWith("#")))
            {
                var c = line.Split('\t'); string sym = c[0], blk = c[1], side = c[2]; double size = double.Parse(c[3], IC);
                List<Prim> ps;
                if (blk.StartsWith("BOX:"))
                { // generated box with abbreviation, 1.6 : 1 proportion
                    string txt = blk.Substring(4); ps = new List<Prim>();
                    double W = 1000, H = 625; var pts = new[] { (-W / 2, -H / 2), (W / 2, -H / 2), (W / 2, H / 2), (-W / 2, H / 2) };
                    for (int i = 0; i < 4; i++) ps.Add(new Prim { K = "L", V = new[] { pts[i].Item1, pts[i].Item2, pts[(i + 1) % 4].Item1, pts[(i + 1) % 4].Item2 } });
                    double th2 = Math.Min(H * 0.5, W * 0.85 / Math.Max(1, txt.Length) / 0.62);
                    ps.Add(new Prim { K = "T", V = new[] { 0.0, 0, th2, 1 }, Text = txt });
                }
                else ps = Get(blk);
                ps = Straighten(ps);
                var (x0, y0, x1, y1) = Bounds(ps);
                double rot = side switch { "right" => 90, "left" => -90, "bottom" => 180, _ => 0 };
                // anchor (before rotation): ceiling/none -> bbox centre; wall -> midpoint of the wall-side edge
                double ax = (x0 + x1) / 2, ay = (y0 + y1) / 2;
                if (side == "top") ay = y1; else if (side == "bottom") ay = y0; else if (side == "left") ax = x0; else if (side == "right") ax = x1;
                double scale = size / Math.Max(x1 - x0, y1 - y0);
                sb.AppendLine($"SYMBOL {sym}");
                sb.AppendLine($"# block '{blk}' wallside={side} bbox {x1 - x0:0.##} x {y1 - y0:0.##}");
                sb.AppendLine(string.Format(IC, "XFORM {0} {1} {2} {3}", -ax, -ay, rot, scale));
                foreach (var p in ps)
                {
                    if (p.K == "L") sb.AppendLine(string.Format(IC, "L {0} {1} {2} {3}", p.V[0], p.V[1], p.V[2], p.V[3]));
                    else if (p.K == "A")
                    {
                        if (Math.Abs(Norm(p.V[4] - p.V[3])) < 1e-6 && Math.Abs(p.V[4] - p.V[3]) > 1) sb.AppendLine(string.Format(IC, "C {0} {1} {2}", p.V[0], p.V[1], p.V[2]));
                        else sb.AppendLine(string.Format(IC, "A {0} {1} {2} {3} {4}", p.V[0], p.V[1], p.V[2], Norm(p.V[3]), Norm(p.V[4])));
                    }
                    else if (p.K == "F") sb.AppendLine("FILLP " + string.Join(" ", p.Poly.Select(q => string.Format(IC, "{0} {1}", q.x, q.y))));
                    else if (p.K == "T") sb.AppendLine(string.Format(IC, "T {0} {1} {2} {3} {4}", p.V[0], p.V[1], p.V[2], p.V[3], p.Text));
                }
                sb.AppendLine("END");
                // preview in final orientation
                var t = ps.Select(p => Xf(p, -ax, -ay, rot)).ToList();
                preview.Add(($"{sym} [{side}]", t));
            }
            File.WriteAllText(a[3], sb.ToString(), Encoding.UTF8);
            int cols = 6, tw = 240, th = 210, rows = (preview.Count + cols - 1) / cols;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, cols * tw, rows * th));
                for (int i = 0; i < preview.Count; i++) DrawTile(dc, preview[i].Item2, new Rect((i % cols) * tw, (i / cols) * th, tw, th), preview[i].Item1);
            }
            SavePng(dv, cols * tw, rows * th, Path.ChangeExtension(a[3], ".png"));
            Console.WriteLine($"{preview.Count} symbols written");
        }
    }

    static double Norm(double a) { a %= 360; if (a < 0) a += 360; return a; }

    // CAD blocks are often slightly off-square (traced / rounded coordinates): lines within 1 degree of horizontal or
    // vertical become exactly horizontal / vertical, arc end angles within 1.5 degrees of a quadrant snap to it.
    static List<Prim> Straighten(List<Prim> ps)
    {
        double tol = Math.Tan(1.0 * Math.PI / 180);
        foreach (var p in ps)
        {
            if (p.K == "L")
            {
                double dx = p.V[2] - p.V[0], dy = p.V[3] - p.V[1];
                if (Math.Abs(dx) > 0 && Math.Abs(dy) <= tol * Math.Abs(dx)) { double y = (p.V[1] + p.V[3]) / 2; p.V[1] = y; p.V[3] = y; }
                else if (Math.Abs(dy) > 0 && Math.Abs(dx) <= tol * Math.Abs(dy)) { double x = (p.V[0] + p.V[2]) / 2; p.V[0] = x; p.V[2] = x; }
            }
            else if (p.K == "A" && Math.Abs(Norm(p.V[4] - p.V[3])) > 1e-6)
            {
                for (int k = 3; k <= 4; k++) { double q = Math.Round(p.V[k] / 90) * 90; if (Math.Abs(p.V[k] - q) <= 1.5) p.V[k] = q; }
            }
        }
        return ps;
    }
    static Prim Xf(Prim p, double tx, double ty, double rotDeg)
    {
        double r = rotDeg * Math.PI / 180;
        (double, double) P(double x, double y) { x += tx; y += ty; return (x * Math.Cos(r) - y * Math.Sin(r), x * Math.Sin(r) + y * Math.Cos(r)); }
        if (p.K == "L") { var (a, b) = P(p.V[0], p.V[1]); var (c, d) = P(p.V[2], p.V[3]); return new Prim { K = "L", V = new[] { a, b, c, d } }; }
        if (p.K == "A") { var (a, b) = P(p.V[0], p.V[1]); return new Prim { K = "A", V = new[] { a, b, p.V[2], p.V[3] + rotDeg, p.V[4] + rotDeg } }; }
        if (p.K == "F") return new Prim { K = "F", Poly = p.Poly.Select(q => P(q.x, q.y)).ToList() };
        var (x, y) = P(p.V[0], p.V[1]); return new Prim { K = "T", V = new[] { x, y, p.V[2], p.V[3] }, Text = p.Text };
    }
}
