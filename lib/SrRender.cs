// SrRender.cs - the single renderer. The CLI and the editor both call this, so what the
// editor previews is byte-for-byte what gets written.
//
// Coordinates in an Ann are IMAGE coordinates, relative to the working bitmap's top-left.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace ScreenRender {

    /// Product identity. The namespace, folder and commands stay "ScreenRender"/sr/srui;
    /// this is the name a human sees.
    public static class App {
        public const string Name = "Bennyhoff Screen Capture";
        public const string Tagline = "screen capture with annotation and redaction";

        /// Where state.json lives. Set once at startup by the PowerShell entry point;
        /// kept separate from config.json, which is yours to hand-edit.
        public static string StateDir = null;
    }

    /// The handful of editor choices worth surviving a restart. Deliberately not in
    /// config.json - these are last-used values, not settings you curate.
    public class EditorState {
        public string Color { get; set; }
        public float Width { get; set; }
        public string RedactMode { get; set; }

        static string FilePath() {
            if (string.IsNullOrWhiteSpace(App.StateDir)) return null;
            return System.IO.Path.Combine(App.StateDir, "state.json");
        }

        public static EditorState Load() {
            try {
                string p = FilePath();
                if (p != null && System.IO.File.Exists(p))
                    return JsonSerializer.Deserialize<EditorState>(System.IO.File.ReadAllText(p))
                           ?? new EditorState();
            } catch { }
            return new EditorState();
        }

        public void Save() {
            try {
                string p = FilePath();
                if (p == null) return;
                System.IO.File.WriteAllText(p,
                    JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            } catch { }   // a read-only tool folder must not break saving a screenshot
        }
    }

    // Property names are deliberately lower-case: they serialize straight into the
    // .srx.json sidecar format that phase 1 already writes.
    public class Ann {
        public string type { get; set; }
        public float[] rect { get; set; }   // box | highlight | redact  -> x,y,w,h
        public float[] from { get; set; }   // arrow
        public float[] to { get; set; }     // arrow
        public float[] at { get; set; }     // badge | text
        public int n { get; set; }          // badge
        public string text { get; set; }    // text
        public string background { get; set; } // text: "none" for no plate
        public string color { get; set; }
        public float width { get; set; }
        public float alpha { get; set; }
        public string mode { get; set; }    // redact: solid | pixelate | blur
        public int block { get; set; }
        public float radius { get; set; }
        public float size { get; set; }     // text point size

        public Ann Clone() {
            var c = (Ann)MemberwiseClone();
            // The coordinate arrays are copied too: a shared one would move the original with its duplicate,
            // uncovering what a redaction was hiding.
            c.rect = rect == null ? null : (float[])rect.Clone();
            c.from = from == null ? null : (float[])from.Clone();
            c.to = to == null ? null : (float[])to.Clone();
            c.at = at == null ? null : (float[])at.Clone();
            return c;
        }

        [JsonIgnore]  // a convenience accessor, not part of the sidecar format
        public bool IsRedact { get { return string.Equals(type, "redact", StringComparison.OrdinalIgnoreCase); } }
    }

    public class Style {
        public string FontFamily { get; set; }
        public string ArrowColor { get; set; }
        public float ArrowWidth { get; set; }
        public bool ArrowOutline { get; set; }
        public string BoxColor { get; set; }
        public float BoxWidth { get; set; }
        public string HighlightColor { get; set; }
        public float HighlightAlpha { get; set; }
        public bool HighlightAdaptive { get; set; }   // adapt the marker to a dark backdrop
        public string BadgeColor { get; set; }
        public float BadgeRadius { get; set; }
        public string TextColor { get; set; }
        public float TextSize { get; set; }
        public string TextBackground { get; set; }
        public string RedactMode { get; set; }
        public int RedactBlock { get; set; }
        public string RedactColor { get; set; }

        // Caption band: a titled strip added ABOVE or BELOW the image at save time.
        // "none" by default so enabling it is always a deliberate per-profile choice.
        public string BandPosition { get; set; }     // none | top | bottom
        public string BandBackground { get; set; }
        public string BandColor { get; set; }
        public float BandTextSize { get; set; }
        public bool BandBold { get; set; }
        public float BandPadding { get; set; }
        public string BandAlign { get; set; }        // left | center
        public bool BandShowStep { get; set; }

        // Border: a frame drawn around the finished image. Matters most on a white page -
        // a screenshot of a white-backgrounded app otherwise bleeds into the document.
        public float BorderWidth { get; set; }       // 0 = no border
        public string BorderColor { get; set; }
        public float BorderRadius { get; set; }

        public static Style Defaults() {
            return new Style {
                FontFamily = "Segoe UI",
                ArrowColor = "#15803D", ArrowWidth = 5f, ArrowOutline = false,
                BoxColor = "#15803D", BoxWidth = 3f,
                HighlightColor = "#FFEB3B", HighlightAlpha = 0.35f, HighlightAdaptive = true,
                BadgeColor = "#15803D", BadgeRadius = 16f,
                TextColor = "#FFFFFF", TextSize = 14f, TextBackground = "#15803D",
                RedactMode = "solid", RedactBlock = 16, RedactColor = "#111111",
                BandPosition = "none", BandBackground = "#1E1E1E", BandColor = "#FFFFFF",
                BandTextSize = 18f, BandBold = true, BandPadding = 12f,
                BandAlign = "left", BandShowStep = true,
                BorderWidth = 1f, BorderColor = "#8C8C8C", BorderRadius = 0f
            };
        }
    }

    public static class Renderer {

        static readonly Bitmap MeasureSurface = new Bitmap(1, 1);

        public static Color Parse(string value, float alpha) {
            Color c;
            if (string.IsNullOrWhiteSpace(value)) c = Color.Red;
            else if (value.StartsWith("#")) c = ColorTranslator.FromHtml(value);
            else c = Color.FromName(value);
            if (alpha >= 1f) return c;
            return Color.FromArgb((int)Math.Round(255 * Math.Max(0f, Math.Min(1f, alpha))), c.R, c.G, c.B);
        }

        static string Pick(string a, string b) { return string.IsNullOrWhiteSpace(a) ? b : a; }
        static float Pick(float a, float b) { return a > 0 ? a : b; }

        static PointF P(float[] v) { return new PointF(v[0], v[1]); }
        static RectangleF R(float[] v) { return new RectangleF(v[0], v[1], v[2], v[3]); }

        public static GraphicsPath RoundedPath(RectangleF r, float radius) {
            var p = new GraphicsPath();
            if (radius <= 0) { p.AddRectangle(r); return p; }
            float d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Font MakeFont(Style s, float sizePx, FontStyle fs) {
            return new Font(s.FontFamily ?? "Segoe UI", sizePx, fs, GraphicsUnit.Pixel);
        }

        public static void Configure(Graphics g) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }

        // --- validation ------------------------------------------------------------
        // Hand-authored and agent-authored -Spec JSON is the main source of malformed
        // annotations. Without this the first missing field surfaces as a bare
        // NullReferenceException from deep inside a draw call.

        /// Returns null when the annotation is usable, otherwise a message naming the
        /// field that is wrong.
        public static string Problem(Ann a, int index) {
            string where = "annotation[" + index + "] type '" + (a == null ? "<null>" : a.type ?? "<null>") + "'";
            if (a == null) return where + ": entry is null.";

            Func<float[], int, string, string> need = (v, n, field) =>
                (v == null || v.Length < n)
                    ? where + ": '" + field + "' must be an array of " + n + " numbers."
                    : null;

            switch ((a.type ?? "").ToLowerInvariant()) {
                case "arrow":     return need(a.from, 2, "from") ?? need(a.to, 2, "to");
                case "box":
                case "highlight":
                case "redact":    return need(a.rect, 4, "rect");
                case "badge":     return need(a.at, 2, "at");
                case "text":
                    return need(a.at, 2, "at")
                        ?? (string.IsNullOrEmpty(a.text) ? where + ": 'text' is empty." : null);
                default:
                    return where + ": unknown type. Expected arrow, box, highlight, badge, text or redact.";
            }
        }

        public static void Validate(IEnumerable<Ann> anns) {
            if (anns == null) return;
            int i = 0;
            foreach (var a in anns) {
                string p = Problem(a, i++);
                if (p != null) throw new ArgumentException(p);
            }
        }

        /// Drops unusable annotations instead of throwing - for reopening a sidecar,
        /// where refusing to open the image would be the worse failure.
        public static Ann[] KeepValid(IEnumerable<Ann> anns, out string[] problems) {
            var good = new List<Ann>();
            var bad = new List<string>();
            int i = 0;
            foreach (var a in anns ?? Enumerable.Empty<Ann>()) {
                string p = Problem(a, i++);
                if (p == null) good.Add(a); else bad.Add(p);
            }
            problems = bad.ToArray();
            return good.ToArray();
        }

        // --- redaction ------------------------------------------------------------
        // Destructive: pixels are replaced in the bitmap. Only "solid" is safe for secrets.

        public static void Redact(Bitmap bmp, Ann a, Style s) {
            var rf = R(a.rect);
            // A width or height typed backwards still hides the area, and edges round outward.
            float left = Math.Min(rf.X, rf.X + rf.Width), right = Math.Max(rf.X, rf.X + rf.Width);
            float top = Math.Min(rf.Y, rf.Y + rf.Height), bottom = Math.Max(rf.Y, rf.Y + rf.Height);
            var r = Rectangle.FromLTRB((int)Math.Floor(left), (int)Math.Floor(top), (int)Math.Ceiling(right), (int)Math.Ceiling(bottom));
            r.Intersect(new Rectangle(0, 0, bmp.Width, bmp.Height));
            if (r.Width <= 0 || r.Height <= 0) return;

            string mode = Pick(a.mode, s.RedactMode ?? "solid").ToLowerInvariant();

            // Anything that is not clearly a cosmetic mode is solid: a typo must never weaken a redaction.
            if (mode != "pixelate" && mode != "blur") {
                using (var g = Graphics.FromImage(bmp))
                using (var brush = new SolidBrush(Opaque(Pick(a.color, s.RedactColor ?? "#111111"))))
                    g.FillRectangle(brush, r);
                return;
            }

            int factor = Math.Max(2, a.block > 0 ? a.block : (s.RedactBlock > 0 ? s.RedactBlock : 16));
            int sw = Math.Max(1, r.Width / factor);
            int sh = Math.Max(1, r.Height / factor);

            using (var small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb)) {
                using (var gs = Graphics.FromImage(small)) {
                    gs.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    gs.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    gs.DrawImage(bmp, new Rectangle(0, 0, sw, sh), r, GraphicsUnit.Pixel);
                }
                using (var g = Graphics.FromImage(bmp)) {
                    g.InterpolationMode = mode == "pixelate" ? InterpolationMode.NearestNeighbor
                                                             : InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImage(small, r, new Rectangle(0, 0, sw, sh), GraphicsUnit.Pixel);
                }
            }
        }

        public static void ApplyRedactions(Bitmap bmp, IEnumerable<Ann> anns, Style s) {
            if (anns == null) return;
            foreach (var a in anns) if (a != null && a.IsRedact) Redact(bmp, a, s);
        }

        /// A redaction colour that is misspelled or see-through would hide nothing, so it becomes opaque.
        static Color Opaque(string value) {
            Color c;
            try { c = Parse(value, 1f); } catch { return Color.Black; }
            if (c.A == 0 && c.R == 0 && c.G == 0 && c.B == 0) return Color.Black;   // unknown colour name
            return Color.FromArgb(255, c.R, c.G, c.B);
        }

        // --- vector annotations ----------------------------------------------------

        public static void Draw(Graphics g, Ann a, Style s, Bitmap backdrop = null) {
            if (a == null) return;
            switch ((a.type ?? "").ToLowerInvariant()) {

                case "arrow": {
                    var c = Parse(Pick(a.color, s.ArrowColor), 1f);
                    float w = Pick(a.width, s.ArrowWidth);
                    PointF p1 = P(a.from), p2 = P(a.to);

                    const float capW = 3.5f, capH = 4f;   // in pen widths
                    // A pale outline underneath keeps the arrow readable over a dark UI.
                    if (s.ArrowOutline) {
                        const float halo = 1.5f;          // pixels of outline on each side
                        float ow = w + halo * 2f;
                        // AdjustableArrowCap is measured in PEN WIDTHS, so reusing the
                        // arrow's cap numbers on a fatter pen blows the head up
                        // proportionally and leaves a big white triangle round the tip.
                        // Solve for a head that is exactly `halo` larger on each side.
                        using (var op = new Pen(Color.FromArgb(217, 255, 255, 255), ow)) {
                            op.StartCap = LineCap.Round;
                            op.CustomEndCap = new AdjustableArrowCap(
                                (capW * w + halo * 2f) / ow,
                                (capH * w + halo * 2f) / ow, true);
                            g.DrawLine(op, p1, p2);
                        }
                    }
                    using (var pen = new Pen(c, w)) {
                        pen.StartCap = LineCap.Round;
                        pen.CustomEndCap = new AdjustableArrowCap(capW, capH, true);
                        g.DrawLine(pen, p1, p2);
                    }
                    break;
                }

                case "box": {
                    var c = Parse(Pick(a.color, s.BoxColor), 1f);
                    float w = Pick(a.width, s.BoxWidth);
                    using (var pen = new Pen(c, w))
                    using (var path = RoundedPath(R(a.rect), a.radius > 0 ? a.radius : 3f))
                        g.DrawPath(pen, path);
                    break;
                }

                case "highlight": {
                    float al = a.alpha > 0 ? a.alpha : s.HighlightAlpha;
                    string col = Pick(a.color, s.HighlightColor);
                    var hr = R(a.rect);

                    // A marker pen works by darkening light paper. Over a dark UI the same
                    // wash just turns the band olive, and turning the alpha UP to restore
                    // the colour crushes the contrast of the light text underneath
                    // (separation 123 -> 38 going from 0.35 to 0.8). So on dark backdrops
                    // keep the wash light and say "marked" with a solid edge instead.
                    bool dark = s.HighlightAdaptive && backdrop != null
                                && MeanLuminance(backdrop, hr) < 110f;

                    if (dark) {
                        using (var brush = new SolidBrush(Parse(col, al * 0.6f)))
                            g.FillRectangle(brush, hr);
                        using (var pen = new Pen(Parse(col, 0.95f), 2f))
                            g.DrawRectangle(pen, hr.X, hr.Y, hr.Width, hr.Height);
                    } else {
                        using (var brush = new SolidBrush(Parse(col, al)))
                            g.FillRectangle(brush, hr);
                    }
                    break;
                }

                case "badge": {
                    float rad = Pick(a.radius, s.BadgeRadius);
                    var r = new RectangleF(a.at[0] - rad, a.at[1] - rad, rad * 2, rad * 2);
                    using (var brush = new SolidBrush(Parse(Pick(a.color, s.BadgeColor), 1f)))
                    using (var ring = new Pen(Color.FromArgb(230, 255, 255, 255), 2f))
                    using (var white = new SolidBrush(Color.White))
                    using (var font = MakeFont(s, rad * 0.95f, FontStyle.Bold))
                    using (var fmt = new StringFormat { Alignment = StringAlignment.Center,
                                                        LineAlignment = StringAlignment.Center }) {
                        g.FillEllipse(brush, r);
                        g.DrawEllipse(ring, r);
                        g.DrawString(a.n.ToString(CultureInfo.InvariantCulture), font, white, r, fmt);
                    }
                    break;
                }

                case "text": {
                    float sz = Pick(a.size, s.TextSize);
                    using (var font = MakeFont(s, sz, FontStyle.Regular))
                    using (var brush = new SolidBrush(Parse(Pick(a.color, s.TextColor), 1f))) {
                        float x = a.at[0], y = a.at[1];
                        string bg = Pick(a.background, s.TextBackground);
                        if (string.Equals(bg, "none", StringComparison.OrdinalIgnoreCase)) bg = null;
                        SizeF sf = g.MeasureString(a.text ?? "", font);
                        if (!string.IsNullOrWhiteSpace(bg)) {
                            const float pad = 6f;
                            var r = new RectangleF(x - pad, y - pad, sf.Width + pad * 2, sf.Height + pad * 2);
                            using (var bb = new SolidBrush(Parse(bg, 1f)))
                            using (var path = RoundedPath(r, 4f))
                                g.FillPath(bb, path);
                        }
                        g.DrawString(a.text ?? "", font, brush, x, y);
                    }
                    break;
                }

                case "redact": break;   // handled destructively before drawing
                default: throw new ArgumentException("Unknown annotation type '" + a.type + "'.");
            }
        }

        public static void DrawVectors(Graphics g, IEnumerable<Ann> anns, Style s, Bitmap backdrop = null) {
            if (anns == null) return;
            foreach (var a in anns) if (a != null && !a.IsRedact) Draw(g, a, s, backdrop);
        }

        /// Full render onto a fresh 32bpp bitmap: redactions first, then vectors, so an
        /// arrow authored before a blur is never swallowed by it.
        public static Bitmap Render(Bitmap src, IEnumerable<Ann> anns, Style s) {
            Validate(anns);
            var outp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(outp)) {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height));
            }
            ApplyRedactions(outp, anns, s);
            using (var g = Graphics.FromImage(outp)) { Configure(g); DrawVectors(g, anns, s, outp); }
            return outp;
        }

        /// Mean luminance under a rectangle, sampled sparsely - this runs per highlight
        /// on every paint, so it must not walk a 4K region pixel by pixel.
        public static float MeanLuminance(Bitmap b, RectangleF rf) {
            var r = Rectangle.Round(rf);
            r.Intersect(new Rectangle(0, 0, b.Width, b.Height));
            if (r.Width <= 0 || r.Height <= 0) return 255f;
            int stepX = Math.Max(1, r.Width / 20), stepY = Math.Max(1, r.Height / 20);
            double sum = 0; int n = 0;
            for (int x = r.X; x < r.Right; x += stepX)
                for (int y = r.Y; y < r.Bottom; y += stepY) {
                    var c = b.GetPixel(x, y);
                    sum += 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
                    n++;
                }
            return n == 0 ? 255f : (float)(sum / n);
        }

        // --- image operations -------------------------------------------------------

        public static Bitmap Crop(Bitmap src, Rectangle r) {
            r.Intersect(new Rectangle(0, 0, src.Width, src.Height));
            if (r.Width <= 0 || r.Height <= 0) throw new ArgumentException("Crop rectangle falls outside the image.");
            var outp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(outp)) {
                Configure(g);
                g.DrawImage(src, new Rectangle(0, 0, r.Width, r.Height), r, GraphicsUnit.Pixel);
            }
            return outp;
        }

        /// Shifts annotations to stay put over a cropped image.
        public static void OffsetAnnotations(IEnumerable<Ann> anns, float dx, float dy) {
            if (anns == null) return;
            foreach (var a in anns) {
                if (a.rect != null) { a.rect[0] += dx; a.rect[1] += dy; }
                if (a.from != null) { a.from[0] += dx; a.from[1] += dy; }
                if (a.to   != null) { a.to[0]   += dx; a.to[1]   += dy; }
                if (a.at   != null) { a.at[0]   += dx; a.at[1]   += dy; }
            }
        }

        public static Bitmap Resize(Bitmap src, int maxWidth) {
            if (maxWidth <= 0 || src.Width <= maxWidth) return null;
            double scale = maxWidth / (double)src.Width;
            int w = maxWidth, h = Math.Max(1, (int)Math.Round(src.Height * scale));
            var outp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(outp)) { Configure(g); g.DrawImage(src, new Rectangle(0, 0, w, h)); }
            return outp;
        }

        /// Normalized band position, or null when there is no band. Throws on a typo so a
        /// bad config value is never silently ignored.
        public static string BandPos(Style s) {
            string pos = (s == null ? "none" : (s.BandPosition ?? "none")).Trim().ToLowerInvariant();
            if (pos.Length == 0 || pos == "none") return null;
            if (pos != "top" && pos != "bottom")
                throw new ArgumentException("BandPosition must be 'none', 'top' or 'bottom' (got '" + s.BandPosition + "').");
            return pos;
        }

        /// Just the strip, rendered at a given width. Split out from CaptionBand so the
        /// editor can preview the real thing rather than an approximation of it.
        /// Returns null when the band is switched off or there is nothing to say.
        public static Bitmap BandStrip(int width, string text, Style s) {
            if (BandPos(s) == null) return null;
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (width < 1) return null;

            float pad  = s.BandPadding  > 0 ? s.BandPadding  : 12f;
            float size = s.BandTextSize > 0 ? s.BandTextSize : 18f;
            bool centre = string.Equals(s.BandAlign, "center", StringComparison.OrdinalIgnoreCase)
                       || string.Equals(s.BandAlign, "centre", StringComparison.OrdinalIgnoreCase);

            using (var font = MakeFont(s, size, s.BandBold ? FontStyle.Bold : FontStyle.Regular))
            using (var fmt = new StringFormat(StringFormatFlags.LineLimit)) {
                fmt.Alignment = centre ? StringAlignment.Center : StringAlignment.Near;
                fmt.LineAlignment = StringAlignment.Center;
                fmt.Trimming = StringTrimming.EllipsisWord;

                float textWidth = Math.Max(10f, width - pad * 2);
                SizeF measured;
                using (var mg = Graphics.FromImage(MeasureSurface)) {
                    mg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    // Long captions wrap rather than being clipped.
                    measured = mg.MeasureString(text, font, new SizeF(textWidth, 10000f), fmt);
                }
                int bandH = (int)Math.Ceiling(measured.Height + pad * 2);

                var strip = new Bitmap(width, bandH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(strip)) {
                    Configure(g);
                    using (var back = new SolidBrush(Parse(s.BandBackground ?? "#1E1E1E", 1f)))
                        g.FillRectangle(back, new Rectangle(0, 0, width, bandH));
                    using (var fore = new SolidBrush(Parse(s.BandColor ?? "#FFFFFF", 1f)))
                        g.DrawString(text, font, fore, new RectangleF(pad, pad, textWidth, measured.Height), fmt);
                }
                return strip;
            }
        }

        /// A titled strip added above or below the image. It GROWS the canvas rather than
        /// overlaying, so it never hides a pixel of the screenshot.
        public static Bitmap CaptionBand(Bitmap src, string text, Style s) {
            var strip = BandStrip(src.Width, text, s);
            if (strip == null) return null;
            using (strip) {
                bool top = BandPos(s) == "top";
                var outp = new Bitmap(src.Width, src.Height + strip.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(outp)) {
                    Configure(g);
                    g.DrawImage(strip, new Rectangle(0, top ? 0 : src.Height, strip.Width, strip.Height));
                    g.DrawImage(src, new Rectangle(0, top ? strip.Height : 0, src.Width, src.Height));
                }
                return outp;
            }
        }

        /// A frame around the image. Like the caption band it GROWS the canvas rather than
        /// painting over the edge pixels, so nothing in the screenshot is lost under it.
        /// Returns null when the border is switched off.
        public static Bitmap Border(Bitmap src, float width, string color, float radius) {
            int b = (int)Math.Round(width);
            if (b <= 0) return null;

            var outp = new Bitmap(src.Width + b * 2, src.Height + b * 2, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(outp)) {
                Configure(g);
                var full = new RectangleF(0, 0, outp.Width, outp.Height);
                using (var brush = new SolidBrush(Parse(color ?? "#8C8C8C", 1f))) {
                    if (radius > 0) {
                        using (var path = RoundedPath(full, radius)) g.FillPath(brush, path);
                    } else g.FillRectangle(brush, full);
                }

                var inner = new RectangleF(b, b, src.Width, src.Height);
                if (radius > 0) {
                    // Clip the image so its square corners do not poke through the rounding.
                    using (var clip = RoundedPath(inner, Math.Max(0, radius - b))) {
                        g.SetClip(clip);
                        g.DrawImage(src, inner);
                        g.ResetClip();
                    }
                } else g.DrawImage(src, inner);
            }
            return outp;
        }

        public static Bitmap Shadow(Bitmap src, int margin, float corner) {
            var outp = new Bitmap(src.Width + margin * 2, src.Height + margin * 2, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(outp)) {
                Configure(g);
                // Concentric translucent rounded rects approximate a soft drop shadow.
                int steps = Math.Max(4, margin / 2);
                for (int i = steps; i >= 1; i--) {
                    float spread = (i / (float)steps) * (margin - 4);
                    float alpha = 0.06f * (1 - (i / (float)steps)) + 0.01f;
                    var r = new RectangleF(margin - spread, margin - spread + 3,
                                           src.Width + spread * 2, src.Height + spread * 2);
                    using (var path = RoundedPath(r, corner + spread / 2))
                    using (var brush = new SolidBrush(Color.FromArgb((int)(255 * alpha), 0, 0, 0)))
                        g.FillPath(brush, path);
                }
                var img = new RectangleF(margin, margin, src.Width, src.Height);
                if (corner > 0) {
                    using (var clip = RoundedPath(img, corner)) { g.SetClip(clip); g.DrawImage(src, img); g.ResetClip(); }
                } else g.DrawImage(src, img);
            }
            return outp;
        }

        // --- geometry, for the editor ------------------------------------------------

        public static RectangleF Bounds(Ann a, Style s) {
            switch ((a.type ?? "").ToLowerInvariant()) {
                case "arrow": {
                    float w = Pick(a.width, s.ArrowWidth) + 6f;
                    var r = RectangleF.FromLTRB(Math.Min(a.from[0], a.to[0]), Math.Min(a.from[1], a.to[1]),
                                                Math.Max(a.from[0], a.to[0]), Math.Max(a.from[1], a.to[1]));
                    r.Inflate(w, w);
                    return r;
                }
                case "badge": {
                    float rad = Pick(a.radius, s.BadgeRadius);
                    return new RectangleF(a.at[0] - rad, a.at[1] - rad, rad * 2, rad * 2);
                }
                case "text": {
                    using (var g = Graphics.FromImage(MeasureSurface))
                    using (var font = MakeFont(s, Pick(a.size, s.TextSize), FontStyle.Regular)) {
                        SizeF sf = g.MeasureString(a.text ?? "", font);
                        return new RectangleF(a.at[0] - 6, a.at[1] - 6, sf.Width + 12, sf.Height + 12);
                    }
                }
                default: return R(a.rect);
            }
        }

        public static void SetBounds(Ann a, RectangleF r, Style s) {
            switch ((a.type ?? "").ToLowerInvariant()) {
                case "arrow": break;                       // moved via its endpoints
                case "badge": a.at = new[] { r.X + r.Width / 2, r.Y + r.Height / 2 }; break;
                case "text":  a.at = new[] { r.X + 6, r.Y + 6 }; break;
                default:      a.rect = new[] { r.X, r.Y, r.Width, r.Height }; break;
            }
        }

        static float DistanceToSegment(PointF p, PointF a, PointF b) {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len2 = dx * dx + dy * dy;
            if (len2 <= 0.0001f) return (float)Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            float t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2));
            float cx = a.X + t * dx, cy = a.Y + t * dy;
            return (float)Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
        }

        public static bool HitTest(Ann a, PointF p, Style s) {
            if (string.Equals(a.type, "arrow", StringComparison.OrdinalIgnoreCase))
                return DistanceToSegment(p, P(a.from), P(a.to)) <= Math.Max(8f, Pick(a.width, s.ArrowWidth) + 5f);
            return Bounds(a, s).Contains(p);
        }

        // --- JSON --------------------------------------------------------------------

        static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
        };

        public static string ToJson(IEnumerable<Ann> anns) {
            return JsonSerializer.Serialize(anns == null ? new Ann[0] : anns.ToArray(), JsonOpts);
        }

        public static Ann[] FromJson(string json) {
            if (string.IsNullOrWhiteSpace(json)) return new Ann[0];
            return JsonSerializer.Deserialize<Ann[]>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Ann[0];
        }
    }

    // -----------------------------------------------------------------------------

    /// Screen capture. Lives in the core rather than the UI because the headless CLI
    /// needs it too.
    public static class Grab {
        public static Rectangle VirtualBounds {
            get {
                var v = System.Windows.Forms.SystemInformation.VirtualScreen;
                return new Rectangle(v.X, v.Y, v.Width, v.Height);
            }
        }

        public static Bitmap Screen(Rectangle r) {
            var bmp = new Bitmap(Math.Max(1, r.Width), Math.Max(1, r.Height), PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
                g.CopyFromScreen(r.X, r.Y, 0, 0, r.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }

        /// Crops a already-captured desktop image, so a region capture needs only one grab.
        public static Bitmap Region(Bitmap desktop, Rectangle virtualBounds, Rectangle sel) {
            return Renderer.Crop(desktop,
                new Rectangle(sel.X - virtualBounds.X, sel.Y - virtualBounds.Y, sel.Width, sel.Height));
        }
    }

    // -----------------------------------------------------------------------------

    public class SaveOptions {
        public string OutputDir { get; set; }
        public string FileNameFormat { get; set; }
        public int MaxWidth { get; set; }
        public bool Shadow { get; set; }
        public float Corner { get; set; }
        public bool Clipboard { get; set; }
        public bool StepsFile { get; set; }
        public string ProfileName { get; set; }
        public string Series { get; set; }
        public string Caption { get; set; }

        public SaveOptions() {
            OutputDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenRender");
            FileNameFormat = "yyyyMMdd-HHmmss";
            Corner = 6f;
            ProfileName = "default";
        }
    }

    public class SaveResult {
        public string Path { get; set; }
        public string Sidecar { get; set; }
        public string StepsPath { get; set; }
        public bool Clipboard { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Step { get; set; }
    }

    public static class Exporter {

        public static string Slug(string text, string fallback) {
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            var sb = new StringBuilder();
            foreach (char c in text) {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(char.ToLowerInvariant(c));
                else if (char.IsWhiteSpace(c) || c == '.' || c == ',') sb.Append('-');
            }
            var s = sb.ToString();
            while (s.Contains("--")) s = s.Replace("--", "-");
            s = s.Trim('-');
            if (s.Length > 60) s = s.Substring(0, 60).Trim('-');
            return string.IsNullOrWhiteSpace(s) ? fallback : s;
        }

        /// STA-only API, called from an MTA CLI as often as from the STA editor, so the
        /// apartment is handled here rather than by every caller.
        public static bool CopyToClipboard(string path) {
            bool ok = false;
            Action work = () => {
                try {
                    using (var img = Image.FromFile(path)) {
                        // Clone: Clipboard must not hold a handle to a file-backed image.
                        using (var copy = new Bitmap(img)) {
                            System.Windows.Forms.Clipboard.SetImage(copy);
                            ok = true;
                        }
                    }
                } catch { ok = false; }
            };
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) work();
            else {
                var t = new Thread(new ThreadStart(work));
                t.SetApartmentState(ApartmentState.STA);
                t.IsBackground = true;
                t.Start();
                t.Join(5000);
            }
            return ok;
        }

        /// What the caption band says: the caption, prefixed with the step number when
        /// this is a numbered series shot and BandShowStep is on.
        public static string BandText(SaveOptions o, Style s, int step) {
            string caption = o.Caption == null ? "" : o.Caption.Trim();
            if (s != null && s.BandShowStep && step > 0)
                return caption.Length > 0 ? "Step " + step + " - " + caption : "Step " + step;
            return caption;
        }

        /// Highest existing NN_ prefix among the PNGs in a folder. Files without a
        /// numeric prefix are ignored rather than shifting the count.
        static int HighestStepPrefix(string dir) {
            int highest = 0;
            foreach (string f in Directory.GetFiles(dir, "*.png", SearchOption.TopDirectoryOnly)) {
                var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(f), @"^(\d+)_");
                int n;
                if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer,
                                              CultureInfo.InvariantCulture, out n) && n > highest)
                    highest = n;
            }
            return highest;
        }

        public static string SeriesDir(SaveOptions o) {
            return Path.Combine(o.OutputDir, Slug(o.Series, "series"));
        }

        /// The step number a save WOULD use, without creating anything. Lets the editor's
        /// clipboard copy show the same "Step N" the saved file will carry.
        public static int PeekStep(SaveOptions o) {
            if (o == null || string.IsNullOrWhiteSpace(o.Series)) return 0;
            string dir = SeriesDir(o);
            return Directory.Exists(dir) ? HighestStepPrefix(dir) + 1 : 1;
        }

        /// Next step number = highest existing NN_ prefix + 1, not the file count.
        /// Counting would reuse a number after a shot is deleted mid-series, silently
        /// overwriting a later step and corrupting the steps.md ordering.
        public static string NextSeriesPath(string dir, string slug, out int step) {
            Directory.CreateDirectory(dir);
            step = HighestStepPrefix(dir) + 1;
            return Path.Combine(dir, string.Format("{0:d2}_{1}.png", step, slug));
        }

        /// THE definition of what an exported image looks like: annotations, then
        /// downscale, then caption band, then border, then shadow. Save and the editor's
        /// clipboard copy both go through here so the two can never drift apart.
        ///
        /// The border goes OUTSIDE the band so the screenshot and its caption are framed
        /// as one card, and inside the shadow so the shadow falls from the frame.
        public static Bitmap Compose(Bitmap working, Ann[] anns, SaveOptions o, Style style, int step) {
            if (style == null) style = Style.Defaults();
            if (o == null) o = new SaveOptions();

            Bitmap img = Renderer.Render(working, anns ?? new Ann[0], style);
            try {
                var resized = Renderer.Resize(img, o.MaxWidth);
                if (resized != null) { img.Dispose(); img = resized; }

                var band = Renderer.CaptionBand(img, BandText(o, style, step), style);
                if (band != null) { img.Dispose(); img = band; }

                var bordered = Renderer.Border(img, style.BorderWidth, style.BorderColor, style.BorderRadius);
                if (bordered != null) { img.Dispose(); img = bordered; }

                if (o.Shadow) { var sh = Renderer.Shadow(img, 18, o.Corner); img.Dispose(); img = sh; }
                return img;
            } catch { img.Dispose(); throw; }
        }

        public static SaveResult Save(Bitmap working, Ann[] anns, SaveOptions o,
                                      string explicitPath, string slug, string source,
                                      Dictionary<string, object> extra, Style style) {
            if (style == null) style = Style.Defaults();
            if (anns == null) anns = new Ann[0];

            string path;
            int step = 0;
            string dir;

            if (!string.IsNullOrWhiteSpace(explicitPath)) {
                path = explicitPath;
                if (string.IsNullOrEmpty(Path.GetExtension(path))) path += ".png";
                dir = Path.GetDirectoryName(path);
            } else {
                string useSlug = Slug(slug, "shot");
                dir = o.OutputDir;
                if (!string.IsNullOrWhiteSpace(o.Series)) {
                    dir = Path.Combine(dir, Slug(o.Series, "series"));
                    path = NextSeriesPath(dir, useSlug, out step);
                } else {
                    string stamp = DateTime.Now.ToString(o.FileNameFormat ?? "yyyyMMdd-HHmmss",
                                                         CultureInfo.InvariantCulture);
                    path = Path.Combine(dir, stamp + "_" + useSlug + ".png");
                    for (int again = 2; File.Exists(path); again++)
                        path = Path.Combine(dir, stamp + "_" + useSlug + "-" + again + ".png");
                }
            }
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Bitmap img = Compose(working, anns, o, style, step);
            try {
                img.Save(path, ImageFormat.Png);
                int fw = img.Width, fh = img.Height;

                bool copied = o.Clipboard && CopyToClipboard(path);

                var sidecar = new Dictionary<string, object> {
                    { "tool", "ScreenRender" },
                    { "version", 1 },
                    { "capturedUtc", DateTime.UtcNow.ToString("o") },
                    { "source", source ?? "" },
                    { "profile", o.ProfileName ?? "default" },
                    { "image", new Dictionary<string, object> { { "path", path }, { "width", fw }, { "height", fh } } },
                    { "annotations", anns },
                    { "note", "Redactions are destructive - the saved PNG contains no recoverable original." }
                };
                if (!string.IsNullOrWhiteSpace(o.Series))  sidecar["series"] = o.Series;
                if (step > 0)                              sidecar["step"] = step;
                if (!string.IsNullOrWhiteSpace(o.Caption)) sidecar["caption"] = o.Caption;
                if (extra != null) foreach (var kv in extra) sidecar[kv.Key] = kv.Value;

                File.WriteAllText(path + ".srx.json",
                    JsonSerializer.Serialize(sidecar, new JsonSerializerOptions {
                        WriteIndented = true,
                        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
                    }), new UTF8Encoding(false));

                string stepsPath = null;
                if (o.StepsFile && !string.IsNullOrWhiteSpace(o.Series) && step > 0) {
                    stepsPath = Path.Combine(dir, "steps.md");
                    if (!File.Exists(stepsPath))
                        File.WriteAllText(stepsPath, "# " + o.Series + "\n", new UTF8Encoding(false));
                    string cap = string.IsNullOrWhiteSpace(o.Caption) ? "_(caption)_" : o.Caption;
                    File.AppendAllText(stepsPath,
                        "\n## Step " + step + " - " + cap + "\n\n" +
                        "![Step " + step + "](" + Path.GetFileName(path) + ")\n",
                        new UTF8Encoding(false));
                }

                return new SaveResult { Path = path, Sidecar = path + ".srx.json", StepsPath = stepsPath,
                                        Clipboard = copied, Width = fw, Height = fh, Step = step };
            } finally { img.Dispose(); }
        }
    }
}
