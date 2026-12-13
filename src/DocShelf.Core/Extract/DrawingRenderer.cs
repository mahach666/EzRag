using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.Tables;
using SkiaSharp;

namespace DocShelf.Extract;

/// <summary>
/// Draws a CAD drawing (model space) as a picture: lines, polylines, arcs, circles, ellipses, splines, solids,
/// dimensions, leaders, block inserts and texts. Everything is drawn dark on white so that "white" CAD colours stay
/// visible. This is a faithful-enough sketch for a vision model and for people, not a CAD viewer: hatches, line
/// types, line weights and 3D are simplified.
/// </summary>
public static class DrawingRenderer
{
    private const int MaxDepth = 8;
    private const int MaxPoints = 4_000_000;

    public static byte[] RenderPng(CadDocument doc, int maxSide = 3200) => RenderPng(doc.ModelSpace.Entities, maxSide);

    /// <summary>
    /// Draws one space given its entities. For a paper layout pass the model space as <paramref name="modelSpace"/>: the
    /// view windows (viewports) of the sheet then show it, clipped, at the scale of the window; the sheet is drawn whole
    /// (<paramref name="trimStrays"/> false), the model is trimmed of far-away stray objects.
    /// </summary>
    public static byte[] RenderPng(IEnumerable<Entity> entities, int maxSide = 3200, IEnumerable<Entity>? modelSpace = null, bool trimStrays = true)
    {
        var scene = new Scene { ViewportSource = modelSpace, TrimStrays = trimStrays };
        scene.Walk(entities, Affine.Identity, default, hasParentColor: false, 0);
        if (scene.PointCount == 0 && scene.Texts.Count == 0) throw new ExtractorException("The drawing has nothing to draw.");

        var (minX, minY, maxX, maxY) = scene.Bounds();
        var width = Math.Max(maxX - minX, 1e-9);
        var height = Math.Max(maxY - minY, 1e-9);
        var pad = Math.Max(width, height) * 0.04;
        minX -= pad; maxX += pad; minY -= pad; maxY += pad;
        width = maxX - minX; height = maxY - minY;
        var scale = maxSide / Math.Max(width, height);
        var pw = Math.Clamp((int)Math.Ceiling(width * scale), 64, maxSide);
        var ph = Math.Clamp((int)Math.Ceiling(height * scale), 64, maxSide);
        // never smaller than a readable drawing, never taller/wider than maxSide
        scale = Math.Min(pw / width, ph / height);

        using var bmp = new SKBitmap(pw, ph, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        SKPoint Map(double x, double y) => new((float)((x - minX) * scale), (float)((maxY - y) * scale));

        void WithClip(int clipId, Action draw)
        {
            if (clipId < 0) { draw(); return; }
            var c = scene.Clips[clipId];
            var a = Map(c.MinX, c.MaxY); var b = Map(c.MaxX, c.MinY);
            canvas.Save();
            canvas.ClipRect(new SKRect(a.X, a.Y, b.X, b.Y), SKClipOperation.Intersect, true);
            draw();
            canvas.Restore();
        }

        // fills first, then lines, then text on top
        foreach (var fill in scene.Fills)
        {
            WithClip(fill.ClipId, () =>
            {
                var builder = new SKPathBuilder();
                for (var i = 0; i < fill.Points.Length; i++)
                {
                    var p = Map(fill.Points[i].X, fill.Points[i].Y);
                    if (i == 0) builder.MoveTo(p); else builder.LineTo(p);
                }
                builder.Close();
                using var path = builder.Detach();
                using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = fill.Color };
                canvas.DrawPath(path, paint);
            });
        }

        var builders = new Dictionary<(uint Color, float Width, int Clip), SKPathBuilder>();
        foreach (var line in scene.Lines)
        {
            if (line.Points.Length < 2) continue;
            var key = ((uint)line.Color, line.Width, line.ClipId);
            if (!builders.TryGetValue(key, out var path)) builders[key] = path = new SKPathBuilder();
            path.MoveTo(Map(line.Points[0].X, line.Points[0].Y));
            for (var i = 1; i < line.Points.Length; i++) path.LineTo(Map(line.Points[i].X, line.Points[i].Y));
            if (line.Closed) path.Close();
        }
        foreach (var ((color, widthPx, clipId), builder) in builders)
        {
            using var path = builder.Detach();
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                Color = new SKColor(color),
                StrokeWidth = widthPx * Math.Max(1f, pw / 1600f),
                StrokeJoin = SKStrokeJoin.Round,
                StrokeCap = SKStrokeCap.Round,
            };
            WithClip(clipId, () => canvas.DrawPath(path, paint));
        }

        var typeface = Fonts.Cyrillic;
        foreach (var t in scene.Texts)
        {
            var size = (float)(t.Height * scale / 0.72);
            if (size < 2.5f) continue;
            WithClip(t.ClipId, () => DrawText(canvas, t, Map(t.X, t.Y), size, (float)scale, typeface));
        }

        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void DrawText(SKCanvas canvas, TextItem t, SKPoint origin, float size, float scale, SKTypeface typeface)
    {
        using var font = new SKFont(typeface, Math.Min(size, 400f)) { ScaleX = (float)Math.Clamp(t.WidthFactor, 0.2, 4) };
        using var paint = new SKPaint { IsAntialias = true, Color = t.Color };
        if (t.FitWidth > 0 && t.Lines.Length == 1 && t.Lines[0].Length > 0)
        {
            // "Fit" squeezes or stretches the text between its two points, "Aligned" also scales the height with it
            var measured = font.MeasureText(t.Lines[0]);
            var wanted = (float)(t.FitWidth * scale);
            if (measured > 1 && wanted > 1)
            {
                var ratio = wanted / measured;
                if (t.KeepRatio) { font.Size = Math.Min(font.Size * ratio, 400f); size = font.Size; }
                else font.ScaleX = (float)Math.Clamp(font.ScaleX * ratio, 0.1, 6);
            }
        }
        var drawn = t.Lines;
        if (t.WrapWidth > 0)
            drawn = [.. t.Lines.SelectMany(l => Wrap(l, x => font.MeasureText(x), (float)(t.WrapWidth * scale)))];
        var lineStep = size * 1.25f;
        canvas.Save();
        canvas.Translate(origin);
        canvas.RotateRadians((float)-t.Rotation);
        var total = lineStep * (drawn.Length - 1);
        // vertical anchor: top lines start below the anchor, bottom lines end on it
        var top = t.VAnchor switch { 0 => 0f, 1 => -total / 2f, _ => -total };
        for (var i = 0; i < drawn.Length; i++)
        {
            var text = drawn[i];
            if (text.Length == 0) continue;
            var w = font.MeasureText(text);
            var x = t.HAnchor switch { 0 => 0f, 1 => -w / 2f, _ => -w };
            var y = top + i * lineStep + (t.VAnchor == 0 ? size * 0.72f : t.VAnchor == 1 ? size * 0.36f : 0f);
            canvas.DrawText(text, x, y, SKTextAlign.Left, font, paint);
        }
        canvas.Restore();
    }

    /// <summary>Greedy word wrap of one line to a width (a word longer than the width stays whole).</summary>
    public static List<string> Wrap(string line, Func<string, float> measure, float maxWidth)
    {
        var result = new List<string>();
        if (maxWidth <= 0 || measure(line) <= maxWidth) { result.Add(line); return result; }
        var current = "";
        foreach (var word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            if (current.Length > 0 && measure(candidate) > maxWidth) { result.Add(current); current = word; }
            else current = candidate;
        }
        if (current.Length > 0) result.Add(current);
        return result.Count == 0 ? [line] : result;
    }

    // -- scene -----------------------------------------------------------------------------------------
    private readonly record struct Pt(double X, double Y);

    private sealed class Line(Pt[] points, bool closed, SKColor color, float width, int clipId)
    {
        public int ClipId { get; } = clipId;
        public Pt[] Points { get; } = points;
        public bool Closed { get; } = closed;
        public SKColor Color { get; } = color;
        public float Width { get; } = width;
    }

    private sealed class Fill(Pt[] points, SKColor color, int clipId)
    {
        public int ClipId { get; } = clipId;
        public Pt[] Points { get; } = points;
        public SKColor Color { get; } = color;
    }

    private sealed class TextItem
    {
        public double X, Y, Height, Rotation, WidthFactor = 1;
        public string[] Lines = [];
        public int HAnchor;   // 0 left, 1 centre, 2 right
        public int VAnchor;   // 0 top (first line hangs below), 1 middle, 2 bottom (last line sits on the anchor)
        public SKColor Color;
        public double FitWidth;        // "Fit" / "Aligned" text: the distance between its two points, in drawing units
        public bool KeepRatio;         // Aligned: height follows the width
        public double WrapWidth;       // MTEXT reference width in drawing units: longer lines wrap
        public int ClipId = -1;
    }

    /// <summary>2D affine transform: x' = A*x + C*y + E, y' = B*x + D*y + F.</summary>
    private readonly record struct Affine(double A, double B, double C, double D, double E, double F)
    {
        public static Affine Identity => new(1, 0, 0, 1, 0, 0);
        public Pt Apply(double x, double y) => new(A * x + C * y + E, B * x + D * y + F);
        public double ScaleY => Math.Sqrt(B * B + D * D);
        public double AngleX => Math.Atan2(B, A);
        /// <summary>this ∘ inner: the inner transform is applied first.</summary>
        public Affine Then(Affine inner) => new(
            A * inner.A + C * inner.B, B * inner.A + D * inner.B,
            A * inner.C + C * inner.D, B * inner.C + D * inner.D,
            A * inner.E + C * inner.F + E, B * inner.E + D * inner.F + F);
    }

    private sealed class Scene
    {
        public readonly List<Line> Lines = [];
        public readonly List<Fill> Fills = [];
        public readonly List<TextItem> Texts = [];
        public readonly List<(double MinX, double MinY, double MaxX, double MaxY)> Clips = [];
        public IEnumerable<Entity>? ViewportSource;
        public bool TrimStrays = true;
        private int _clip = -1;
        private readonly SKColor _ink = new(20, 20, 20);
        public int PointCount;

        public (double MinX, double MinY, double MaxX, double MaxY) Bounds()
        {
            var xs = new List<double>(Math.Min(PointCount, 1_000_000));
            var ys = new List<double>(xs.Capacity);
            void Add(double x, double y)
            {
                if (double.IsFinite(x) && double.IsFinite(y) && xs.Count < 2_000_000) { xs.Add(x); ys.Add(y); }
            }
            foreach (var l in Lines) if (l.ClipId < 0) foreach (var p in l.Points) Add(p.X, p.Y);
            foreach (var f in Fills) if (f.ClipId < 0) foreach (var p in f.Points) Add(p.X, p.Y);
            // what a view window shows is limited to the window
            foreach (var c in Clips) { Add(c.MinX, c.MinY); Add(c.MaxX, c.MaxY); }
            foreach (var t in Texts)
            {
                if (t.ClipId >= 0) continue;
                // a generous box around the text: width from the longest line, height from the line count
                var chars = t.Lines.Length == 0 ? 0 : t.Lines.Max(s => s.Length);
                var w = t.FitWidth > 0 ? t.FitWidth : chars * t.Height * 0.85 * t.WidthFactor;
                var wrapLines = 1;
                if (t.WrapWidth > 0 && w > t.WrapWidth) { wrapLines = (int)Math.Ceiling(w / t.WrapWidth); w = t.WrapWidth; }
                var left = t.HAnchor switch { 0 => 0.0, 1 => -w / 2, _ => -w };
                var rows = t.Lines.Length * wrapLines;
                var up = t.Height * 1.3 * (t.VAnchor == 2 ? rows : 1);
                var down = t.Height * 1.3 * (t.VAnchor == 0 ? rows : 1);
                var cos = Math.Cos(t.Rotation); var sin = Math.Sin(t.Rotation);
                foreach (var (dx, dy) in new[] { (left, -down), (left + w, -down), (left, up), (left + w, up) })
                    Add(t.X + dx * cos - dy * sin, t.Y + dx * sin + dy * cos);
            }
            if (xs.Count == 0) return (0, 0, 1, 1);
            var full = (xs.Min(), ys.Min(), xs.Max(), ys.Max());
            if (!TrimStrays || xs.Count < 400) return full;
            // a few stray objects far away from the drawing must not shrink everything to a dot: cut the outermost 0.2 %
            // unless that changes almost nothing. Sheets (frame, title block) come with TrimStrays off.
            var sx = xs.ToList(); var sy = ys.ToList();
            sx.Sort(); sy.Sort();
            double Q(List<double> v, double q) => v[(int)Math.Clamp(q * (v.Count - 1), 0, v.Count - 1)];
            var trimmed = (Q(sx, 0.002), Q(sy, 0.002), Q(sx, 0.998), Q(sy, 0.998));
            var fullW = full.Item3 - full.Item1; var fullH = full.Item4 - full.Item2;
            var trimW = trimmed.Item3 - trimmed.Item1; var trimH = trimmed.Item4 - trimmed.Item2;
            return fullW <= 1.5 * trimW && fullH <= 1.5 * trimH ? full : trimmed;
        }

        private SKColor ColorOf(Entity e, SKColor parent, bool hasParent)
        {
            var c = e.Color;
            if (c.IsByBlock) return hasParent ? parent : _ink;
            if (c.IsByLayer)
            {
                var layerColor = e.Layer?.Color ?? default;
                if (layerColor.IsByLayer || layerColor.IsByBlock) return _ink;
                return Dark(layerColor);
            }
            return Dark(c);
        }

        private static SKColor Dark(Color c)
        {
            double r = c.R, g = c.G, b = c.B;
            var lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            if (lum > 0.92) return new SKColor(20, 20, 20);            // white (ACI 7) is "black" on paper
            if (lum > 0.55)
            {
                var k = 0.62 + (1 - lum) * 0.5;                          // yellow, light green, cyan: darken
                return new SKColor((byte)(r * k), (byte)(g * k), (byte)(b * k));
            }
            return new SKColor((byte)r, (byte)g, (byte)b);
        }

        private bool Visible(Entity e)
        {
            if (e.IsInvisible) return false;
            var layer = e.Layer;
            return layer is null || (layer.IsOn && !layer.Flags.HasFlag(LayerFlags.Frozen));
        }

        private static float Width(Entity e) => e.LineWeight switch
        {
            LineWeightType.W40 or LineWeightType.W50 or LineWeightType.W53 or LineWeightType.W60 => 1.8f,
            LineWeightType.W70 or LineWeightType.W80 or LineWeightType.W90 => 2.4f,
            LineWeightType.W100 or LineWeightType.W106 or LineWeightType.W120 or LineWeightType.W140
                or LineWeightType.W158 or LineWeightType.W200 or LineWeightType.W211 => 3f,
            _ => 1.3f,
        };

        private void AddLine(Pt[] pts, bool closed, Entity e, SKColor color)
        {
            if (pts.Length < 2) return;
            PointCount += pts.Length;
            Lines.Add(new Line(pts, closed, color, Width(e), _clip));
        }

        public void Walk(IEnumerable<Entity> entities, Affine m, SKColor parentColor, bool hasParentColor, int depth)
        {
            foreach (var e in entities)
            {
                if (PointCount > MaxPoints) return;
                if (e is not Viewport && !Visible(e)) continue;
                var color = ColorOf(e, parentColor, hasParentColor);
                switch (e)
                {
                    case ACadSharp.Entities.Line l:
                        AddLine([Tx(m, l.StartPoint.X, l.StartPoint.Y, l.Normal.Z), Tx(m, l.EndPoint.X, l.EndPoint.Y, l.Normal.Z)], false, e, color);
                        break;
                    case LwPolyline lw:
                        {
                            var pts = lw.Vertices.Select(v => (X: v.Location.X, Y: v.Location.Y, v.Bulge)).ToList();
                            AddLine(Bulged(pts, lw.IsClosed, m, lw.Normal.Z), lw.IsClosed, e, color);
                            break;
                        }
                    case Polyline2D p2:
                        {
                            var pts = p2.Vertices.Select(v => (X: v.Location.X, Y: v.Location.Y, v.Bulge)).ToList();
                            AddLine(Bulged(pts, p2.IsClosed, m, p2.Normal.Z), p2.IsClosed, e, color);
                            break;
                        }
                    case Polyline3D p3:
                        AddLine(p3.Vertices.Select(v => Tx(m, v.Location.X, v.Location.Y, 1)).ToArray(), p3.IsClosed, e, color);
                        break;
                    case Arc a:
                        AddLine(ArcPoints(a.Center.X, a.Center.Y, a.Radius, a.StartAngle, a.EndAngle, m, a.Normal.Z), false, e, color);
                        break;
                    case Circle c:
                        AddLine(ArcPoints(c.Center.X, c.Center.Y, c.Radius, 0, 2 * Math.PI, m, c.Normal.Z), true, e, color);
                        break;
                    case Ellipse el:
                        AddLine(EllipsePoints(el, m), el.IsFullEllipse, e, color);
                        break;
                    case Spline sp:
                        AddLine(SplinePoints(sp, m), sp.IsClosed, e, color);
                        break;
                    case Leader ld:
                        AddLine(ld.Vertices.Select(v => Tx(m, v.X, v.Y, ld.Normal.Z)).ToArray(), false, e, color);
                        break;
                    case Solid so:
                        {
                            var pts = new[] { so.FirstCorner, so.SecondCorner, so.FourthCorner, so.ThirdCorner }
                                .Select(p => Tx(m, p.X, p.Y, so.Normal.Z)).ToArray();
                            PointCount += 4;
                            Fills.Add(new Fill(pts, color, _clip));
                            break;
                        }
                    case Face3D f3:
                        AddLine(new[] { f3.FirstCorner, f3.SecondCorner, f3.ThirdCorner, f3.FourthCorner }.Select(p => Tx(m, p.X, p.Y, 1)).ToArray(), true, e, color);
                        break;
                    case AttributeDefinition ad when !ad.Flags.HasFlag(AttributeFlags.Constant):
                        break; // the template of a field: the values are the attributes of each insert
                    case TextEntity t when !string.IsNullOrWhiteSpace(t.Value):
                        AddText(t, m, color);
                        break;
                    case MText mt:
                        AddMText(mt, m, color);
                        break;
                    case Dimension d:
                        if (depth < MaxDepth && d.Block is { } dimBlock && dimBlock.Entities.Any())
                            Walk(dimBlock.Entities, m, color, true, depth + 1);
                        else if (!string.IsNullOrEmpty(d.Text) && d.Text != "<>")
                            Texts.Add(new TextItem { X = Tx(m, d.TextMiddlePoint.X, d.TextMiddlePoint.Y, 1).X, Y = Tx(m, d.TextMiddlePoint.X, d.TextMiddlePoint.Y, 1).Y, Height = Math.Max(1e-6, 2.5 * m.ScaleY), Lines = [CadText.Clean(d.Text.Replace("<>", d.Measurement.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)))], HAnchor = 1, VAnchor = 1, Color = color });
                        break;
                    case Insert ins:
                        WalkInsert(ins, m, color, depth);
                        break;
                    case Viewport vp:
                        WalkViewport(vp, m, depth);
                        break;
                }
            }
        }

        /// <summary>A view window of a sheet: the model, clipped to the window, at the window's scale.</summary>
        private void WalkViewport(Viewport vp, Affine m, int depth)
        {
            if (ViewportSource is null || _clip >= 0 || depth >= MaxDepth) return;
            if (vp.RepresentsPaper || vp.Width <= 0 || vp.Height <= 0 || vp.ViewHeight <= 0) return;
            // only plan views (looking straight down); 3D views are not drawn
            if (vp.ViewDirection.Z < 0.99) return;
            var s = vp.Height / vp.ViewHeight;
            var twist = -vp.TwistAngle;
            var (cos, sin) = (Math.Cos(twist), Math.Sin(twist));
            double vcx = vp.ViewCenter.X + vp.ViewTarget.X, vcy = vp.ViewCenter.Y + vp.ViewTarget.Y;
            var view = new Affine(s * cos, s * sin, -s * sin, s * cos,
                vp.Center.X - (s * cos * vcx - s * sin * vcy), vp.Center.Y - (s * sin * vcx + s * cos * vcy));
            var inner = m.Then(view);
            var corner1 = m.Apply(vp.Center.X - vp.Width / 2, vp.Center.Y - vp.Height / 2);
            var corner2 = m.Apply(vp.Center.X + vp.Width / 2, vp.Center.Y + vp.Height / 2);
            Clips.Add((Math.Min(corner1.X, corner2.X), Math.Min(corner1.Y, corner2.Y), Math.Max(corner1.X, corner2.X), Math.Max(corner1.Y, corner2.Y)));
            var before = _clip;
            _clip = Clips.Count - 1;
            try { Walk(ViewportSource, inner, default, false, depth + 1); }
            finally { _clip = before; }
        }

        private void WalkInsert(Insert ins, Affine m, SKColor color, int depth)
        {
            if (depth >= MaxDepth || ins.Block is not { } block) return;
            var sx = Math.Abs(ins.XScale) < 1e-12 ? 1 : ins.XScale;
            var sy = Math.Abs(ins.YScale) < 1e-12 ? 1 : ins.YScale;
            if (ins.Normal.Z < 0) sx = -sx;
            var cos = Math.Cos(ins.Rotation);
            var sin = Math.Sin(ins.Rotation);
            var bp = block.BlockEntity?.BasePoint ?? default;
            var rows = Math.Clamp((int)ins.RowCount, 1, 50);
            var cols = Math.Clamp((int)ins.ColumnCount, 1, 50);
            for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
            {
                var ox = c * ins.ColumnSpacing;
                var oy = r * ins.RowSpacing;
                // local point p -> ((p - base) scaled, rotated) + insert point + array offset (in the rotated frame)
                var local = new Affine(
                    sx * cos, sx * sin, -sy * sin, sy * cos,
                    ins.InsertPoint.X + ox * cos - oy * sin - (sx * cos * bp.X - sy * sin * bp.Y),
                    ins.InsertPoint.Y + ox * sin + oy * cos - (sx * sin * bp.X + sy * cos * bp.Y));
                var inner = m.Then(local);
                Walk(block.Entities, inner, color, true, depth + 1);
            }
            foreach (var attr in ins.Attributes)
            {
                if (attr.IsInvisible || string.IsNullOrWhiteSpace(attr.Value)) continue;
                AddText(attr, m, ColorOf(attr, color, true));
            }
        }

        private static Pt Tx(Affine m, double x, double y, double normalZ) => m.Apply(normalZ < 0 ? -x : x, y);

        private static Pt[] Bulged(List<(double X, double Y, double Bulge)> v, bool closed, Affine m, double nz)
        {
            var result = new List<Pt>(v.Count + 8);
            var count = closed ? v.Count : v.Count - 1;
            for (var i = 0; i < v.Count; i++)
            {
                var a = v[i];
                result.Add(Tx(m, a.X, a.Y, nz));
                if (i >= count || Math.Abs(a.Bulge) < 1e-9) continue;
                var b = v[(i + 1) % v.Count];
                var dx = b.X - a.X; var dy = b.Y - a.Y;
                var chord = Math.Sqrt(dx * dx + dy * dy);
                if (chord < 1e-12) continue;
                var theta = 4 * Math.Atan(a.Bulge);                      // included angle, signed
                var radius = chord / (2 * Math.Sin(Math.Abs(theta) / 2));
                var mx = (a.X + b.X) / 2; var my = (a.Y + b.Y) / 2;
                var h = radius * Math.Cos(theta / 2);                     // centre offset along the chord normal
                var nxu = -dy / chord; var nyu = dx / chord;
                var cx = mx + nxu * h * Math.Sign(a.Bulge); var cy = my + nyu * h * Math.Sign(a.Bulge);
                var start = Math.Atan2(a.Y - cy, a.X - cx);
                var steps = Math.Clamp((int)(Math.Abs(theta) / (Math.PI / 24)) + 1, 2, 48);
                for (var s = 1; s < steps; s++)
                {
                    var ang = start + theta * s / steps;
                    result.Add(Tx(m, cx + Math.Abs(radius) * Math.Cos(ang), cy + Math.Abs(radius) * Math.Sin(ang), nz));
                }
            }
            return result.ToArray();
        }

        private static Pt[] ArcPoints(double cx, double cy, double r, double a0, double a1, Affine m, double nz)
        {
            while (a1 <= a0) a1 += 2 * Math.PI;
            var sweep = a1 - a0;
            var steps = Math.Clamp((int)(sweep / (Math.PI / 36)) + 2, 4, 96);
            var pts = new Pt[steps + 1];
            for (var i = 0; i <= steps; i++)
            {
                var a = a0 + sweep * i / steps;
                pts[i] = Tx(m, cx + r * Math.Cos(a), cy + r * Math.Sin(a), nz);
            }
            return pts;
        }

        private static Pt[] EllipsePoints(Ellipse el, Affine m)
        {
            var ax = el.MajorAxisEndPoint.X; var ay = el.MajorAxisEndPoint.Y;
            var ratio = el.RadiusRatio;
            var t0 = el.IsFullEllipse ? 0 : el.StartParameter;
            var t1 = el.IsFullEllipse ? 2 * Math.PI : el.EndParameter;
            while (t1 <= t0) t1 += 2 * Math.PI;
            var steps = Math.Clamp((int)((t1 - t0) / (Math.PI / 36)) + 2, 8, 96);
            var pts = new Pt[steps + 1];
            for (var i = 0; i <= steps; i++)
            {
                var t = t0 + (t1 - t0) * i / steps;
                var x = el.Center.X + ax * Math.Cos(t) - ay * ratio * Math.Sin(t);
                var y = el.Center.Y + ay * Math.Cos(t) + ax * ratio * Math.Sin(t);
                pts[i] = Tx(m, x, y, el.Normal.Z);
            }
            return pts;
        }

        private static Pt[] SplinePoints(Spline sp, Affine m)
        {
            var source = sp.FitPoints.Count >= 2 ? sp.FitPoints : sp.ControlPoints;
            if (source.Count < 2) return [];
            var degree = sp.Degree;
            var useBSpline = sp.FitPoints.Count < 2 && sp.ControlPoints.Count > degree && degree >= 1
                && sp.Knots.Count == sp.ControlPoints.Count + degree + 1;
            if (!useBSpline) return source.Select(p => Tx(m, p.X, p.Y, sp.Normal.Z)).ToArray();
            var cp = sp.ControlPoints; var knots = sp.Knots;
            var lo = knots[degree]; var hi = knots[cp.Count];
            var steps = Math.Clamp(cp.Count * 8, 16, 400);
            var pts = new List<Pt>(steps + 1);
            for (var i = 0; i <= steps; i++)
            {
                var t = lo + (hi - lo) * i / steps;
                if (i == steps) t = hi - (hi - lo) * 1e-9;
                var k = degree;
                while (k < cp.Count - 1 && knots[k + 1] <= t) k++;
                var d = new (double X, double Y)[degree + 1];
                for (var j = 0; j <= degree; j++) d[j] = (cp[j + k - degree].X, cp[j + k - degree].Y);
                for (var r = 1; r <= degree; r++)
                {
                    for (var j = degree; j >= r; j--)
                    {
                        var den = knots[j + 1 + k - r] - knots[j + k - degree];
                        var alpha = Math.Abs(den) < 1e-12 ? 0 : (t - knots[j + k - degree]) / den;
                        d[j] = ((1 - alpha) * d[j - 1].X + alpha * d[j].X, (1 - alpha) * d[j - 1].Y + alpha * d[j].Y);
                    }
                }
                pts.Add(Tx(m, d[degree].X, d[degree].Y, sp.Normal.Z));
            }
            return pts.ToArray();
        }

        private void AddText(TextEntity t, Affine m, SKColor color)
        {
            var h = t.Height > 0 ? t.Height : 2.5;
            var horizontal = t.HorizontalAlignment;
            var stretched = horizontal is TextHorizontalAlignment.Aligned or TextHorizontalAlignment.Fit;
            var useAlign = horizontal is not TextHorizontalAlignment.Left || t.VerticalAlignment is not TextVerticalAlignmentType.Baseline;
            var hasSecondPoint = t.AlignmentPoint.X != 0 || t.AlignmentPoint.Y != 0;
            // Aligned / Fit text runs from the insertion point to the second point; the others hang on the alignment point
            var anchor = !stretched && useAlign && hasSecondPoint ? t.AlignmentPoint : t.InsertPoint;
            var p = Tx(m, anchor.X, anchor.Y, t.Normal.Z);
            var rotation = t.Rotation;
            double fit = 0;
            if (stretched && hasSecondPoint)
            {
                var end = Tx(m, t.AlignmentPoint.X, t.AlignmentPoint.Y, t.Normal.Z);
                var (dx, dy) = (end.X - p.X, end.Y - p.Y);
                fit = Math.Sqrt(dx * dx + dy * dy);
                if (fit > 0) rotation = Math.Atan2(dy, dx) - m.AngleX;
            }
            Texts.Add(new TextItem
            {
                X = p.X, Y = p.Y,
                Height = h * m.ScaleY,
                Rotation = rotation + m.AngleX,
                WidthFactor = t.WidthFactor > 0 ? t.WidthFactor : 1,
                Lines = [CadText.Clean(t.Value).Replace("\n", " ")],
                HAnchor = horizontal switch { TextHorizontalAlignment.Center or TextHorizontalAlignment.Middle => 1, TextHorizontalAlignment.Right => 2, _ => 0 },
                // single line: "baseline" and "bottom" put the text above the anchor, "middle" centres, "top" hangs below
                VAnchor = horizontal == TextHorizontalAlignment.Middle ? 1
                    : t.VerticalAlignment switch { TextVerticalAlignmentType.Top => 0, TextVerticalAlignmentType.Middle => 1, _ => 2 },
                FitWidth = fit,
                KeepRatio = horizontal == TextHorizontalAlignment.Aligned,
                Color = color,
                ClipId = _clip,
            });
            PointCount += 2;
        }

        private void AddMText(MText mt, Affine m, SKColor color)
        {
            var lines = CadText.Clean(mt.Value).Split('\n');
            if (lines.Length == 0 || lines.All(string.IsNullOrWhiteSpace)) return;
            var p = m.Apply(mt.InsertPoint.X, mt.InsertPoint.Y);
            var h = mt.Height > 0 ? mt.Height : 2.5;
            var rotation = mt.Rotation + m.AngleX;
            var at = mt.AttachmentPoint;
            Texts.Add(new TextItem
            {
                X = p.X, Y = p.Y,
                Height = h * m.ScaleY,
                Rotation = rotation,
                Lines = lines,
                HAnchor = at is AttachmentPointType.TopCenter or AttachmentPointType.MiddleCenter or AttachmentPointType.BottomCenter ? 1
                    : at is AttachmentPointType.TopRight or AttachmentPointType.MiddleRight or AttachmentPointType.BottomRight ? 2 : 0,
                VAnchor = at is AttachmentPointType.MiddleLeft or AttachmentPointType.MiddleCenter or AttachmentPointType.MiddleRight ? 1
                    : at is AttachmentPointType.BottomLeft or AttachmentPointType.BottomCenter or AttachmentPointType.BottomRight ? 2 : 0,
                Color = color,
                WrapWidth = mt.RectangleWidth > 0 ? mt.RectangleWidth * m.ScaleY : 0,
                ClipId = _clip,
            });
            PointCount += 2;
        }
    }

    /// <summary>A typeface that has Cyrillic (the default one on a bare Linux box may not).</summary>
    private static class Fonts
    {
        public static readonly SKTypeface Cyrillic = Pick();

        private static SKTypeface Pick()
        {
            foreach (var name in new[] { "DejaVu Sans", "Liberation Sans", "Arial", "Noto Sans" })
            {
                var tf = SKTypeface.FromFamilyName(name);
                if (tf is null) continue;
                using var font = new SKFont(tf);
                if (font.ContainsGlyph('Ж')) return tf;
            }
            return SKFontManager.Default.MatchCharacter('Ж') ?? SKTypeface.Default;
        }
    }
}
