// SrUi.cs - the interactive side: drag-to-select overlay, annotation editor, tray app.
// Everything here renders and saves through Renderer/Exporter in SrRender.cs, so the
// preview in the editor is produced by the same code that writes the PNG.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ScreenRender {

    /// Single-line text prompt. WinForms has no built-in one and the editor needs it for
    /// the text tool and step captions.
    public static class Prompt {
        public static string Show(IWin32Window owner, string title, string label, string initial) {
            using (var f = new Form()) {
                f.Text = title;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
                f.MinimizeBox = f.MaximizeBox = false;
                f.ClientSize = new Size(440, 116);

                var lbl = new Label { Text = label, Left = 12, Top = 12, Width = 416, AutoSize = false };
                var box = new TextBox { Left = 12, Top = 36, Width = 416, Text = initial ?? "" };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 272, Top = 72, Width = 74 };
                var no = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 354, Top = 72, Width = 74 };

                f.Controls.AddRange(new Control[] { lbl, box, ok, no });
                f.AcceptButton = ok; f.CancelButton = no;
                box.SelectAll();
                return f.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
            }
        }
    }

    // ---------------------------------------------------------------------------------

    /// Dimmed full-desktop overlay. Drag for a region, or click a window to snap to it.
    /// The desktop is captured *before* the overlay appears, so the screen looks frozen
    /// and the overlay never captures itself.
    ///
    /// SPEED (2026-11-05): this used to repaint the whole virtual desktop through GDI+
    /// (DrawImage of every monitor plus an alpha-blended full-screen dim) on EVERY mouse
    /// move, which lagged badly on multi-monitor / high-res setups. Now the bright and
    /// the dimmed desktop are rendered ONCE into GDI bitmaps, painting is plain BitBlt,
    /// and each mouse move invalidates only what changed (box edges, size tag,
    /// magnifier). No per-frame alpha blending over the screen at all.
    public class OverlayForm : Form {
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        const uint SRCCOPY = 0x00CC0020;

        readonly Bitmap _desktop;
        readonly Rectangle _v;
        readonly List<KeyValuePair<Rectangle, string>> _windows = new List<KeyValuePair<Rectangle, string>>();

        // GDI copies of the bright and dimmed desktop, selected into memory DCs.
        IntPtr _brightDC, _dimDC, _brightBmp, _dimBmp, _oldBright, _oldDim;

        readonly Font _tagFont = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
        readonly Font _hintFont = new Font("Segoe UI", 15f, FontStyle.Regular, GraphicsUnit.Pixel);
        readonly SolidBrush _tagBack = new SolidBrush(Color.FromArgb(20, 20, 20));
        readonly Pen _boxPen = new Pen(Color.FromArgb(211, 47, 47), 2f);
        readonly Pen _crossPen = new Pen(Color.FromArgb(211, 47, 47), 1f);
        readonly Pen _framePen = new Pen(Color.FromArgb(250, 250, 250), 2f);

        const int MagBox = 116, MagZoom = 8;

        Point _start, _cur;
        bool _dragging;
        Rectangle _hover = Rectangle.Empty;
        Rectangle _lastBox = Rectangle.Empty;
        Rectangle _lastDeco = Rectangle.Empty;
        Rectangle _hintRect = Rectangle.Empty;

        public Rectangle Selection { get; private set; }
        public string SelectionLabel { get; private set; }

        OverlayForm(Bitmap desktop, Rectangle v) {
            _desktop = desktop; _v = v;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = v;
            TopMost = true;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                   | ControlStyles.Opaque, true);

            BuildGdiCopies();

            // Snapshot the window list up front: once the overlay is up, the only window
            // under the cursor is the overlay itself.
            foreach (var line in Native.ListWindows()) {
                var f = line.Split(new[] { '|' }, 6);
                var r = new Rectangle(int.Parse(f[2]), int.Parse(f[3]), int.Parse(f[4]), int.Parse(f[5]));
                if (r.Width > 1 && r.Height > 1 && !string.Equals(f[1], "Program Manager", StringComparison.Ordinal))
                    _windows.Add(new KeyValuePair<Rectangle, string>(r, f[1]));
            }
        }

        /// One-time cost: bright copy + a pre-dimmed copy, both as GDI bitmaps so the
        /// per-frame work is a straight BitBlt instead of GDI+ scaling/blending.
        void BuildGdiCopies() {
            using (var dim = new Bitmap(_desktop.Width, _desktop.Height, PixelFormat.Format32bppPArgb)) {
                using (var g = Graphics.FromImage(dim)) {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImageUnscaled(_desktop, 0, 0);
                    g.CompositingMode = CompositingMode.SourceOver;
                    using (var b = new SolidBrush(Color.FromArgb(120, 0, 0, 0))) g.FillRectangle(b, 0, 0, dim.Width, dim.Height);
                }
                _brightBmp = _desktop.GetHbitmap();
                _dimBmp = dim.GetHbitmap();
            }
            _brightDC = CreateCompatibleDC(IntPtr.Zero);
            _dimDC = CreateCompatibleDC(IntPtr.Zero);
            _oldBright = SelectObject(_brightDC, _brightBmp);
            _oldDim = SelectObject(_dimDC, _dimBmp);
        }

        void FreeGdiCopies() {
            if (_brightDC != IntPtr.Zero) { SelectObject(_brightDC, _oldBright); DeleteDC(_brightDC); _brightDC = IntPtr.Zero; }
            if (_dimDC != IntPtr.Zero) { SelectObject(_dimDC, _oldDim); DeleteDC(_dimDC); _dimDC = IntPtr.Zero; }
            if (_brightBmp != IntPtr.Zero) { DeleteObject(_brightBmp); _brightBmp = IntPtr.Zero; }
            if (_dimBmp != IntPtr.Zero) { DeleteObject(_dimBmp); _dimBmp = IntPtr.Zero; }
        }

        /// Returns the chosen rectangle in virtual-screen coordinates, or Rectangle.Empty
        /// if the user cancelled. `label` describes what was picked, for the filename.
        public static Rectangle Select(Bitmap desktop, Rectangle v, out string label) {
            using (var f = new OverlayForm(desktop, v)) {
                f.ShowDialog();
                label = f.SelectionLabel;
                return f.Selection;
            }
        }

        Point ToVirtual(Point client) { return new Point(client.X + _v.X, client.Y + _v.Y); }
        Rectangle ToClient(Rectangle virt) { return new Rectangle(virt.X - _v.X, virt.Y - _v.Y, virt.Width, virt.Height); }

        static Rectangle Normalize(Point a, Point b) {
            return Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        }

        Rectangle Active() {
            return _dragging ? Normalize(_start, _cur)
                 : (_hover != Rectangle.Empty ? ToClient(_hover) : Rectangle.Empty);
        }

        Rectangle MagRect() {
            var c = _cur;
            int mx = c.X + 22, my = c.Y + 22;
            if (mx + MagBox + 8 > ClientSize.Width) mx = c.X - MagBox - 22;
            if (my + MagBox + 30 > ClientSize.Height) my = c.Y - MagBox - 40;
            return new Rectangle(mx, my, MagBox, MagBox);
        }

        /// Magnifier + its coordinate tag, padded.
        Rectangle DecoRect() {
            var m = MagRect();
            return Rectangle.FromLTRB(m.Left - 4, m.Top - 4, m.Right + 140, m.Bottom + 32);
        }

        /// Invalidate only what changed. When the box moves, pixels change only between
        /// the old and new edges (bright <-> dim) plus the border/tag, so we repaint the
        /// symmetric difference as four strips per box instead of the whole union.
        void InvalidateChanges() {
            var box = Active();
            if (box != _lastBox) {
                InvalidateBoxEdges(_lastBox, box);
                _lastBox = box;
            }
            var deco = DecoRect();
            if (_lastDeco != Rectangle.Empty) Invalidate(_lastDeco);
            Invalidate(deco);
            _lastDeco = deco;
        }

        void InvalidateBoxEdges(Rectangle a, Rectangle b) {
            if (a == Rectangle.Empty || b == Rectangle.Empty || !a.IntersectsWith(b)) {
                InvalidateFrame(a, true); InvalidateFrame(b, true);
                if (a != Rectangle.Empty) Invalidate(Rectangle.Inflate(a, 2, 2));
                if (b != Rectangle.Empty) Invalidate(Rectangle.Inflate(b, 2, 2));
                return;
            }
            // Overlapping boxes: the band between corresponding edges changes.
            const int p = 3;      // border pen + rounding
            int top = Math.Min(a.Top, b.Top) - p, bot = Math.Max(a.Bottom, b.Bottom) + p;
            int left = Math.Min(a.Left, b.Left) - p, right = Math.Max(a.Right, b.Right) + p;
            Invalidate(Rectangle.FromLTRB(left, Math.Min(a.Top, b.Top) - p, right, Math.Max(a.Top, b.Top) + p));
            Invalidate(Rectangle.FromLTRB(left, Math.Min(a.Bottom, b.Bottom) - p, right, Math.Max(a.Bottom, b.Bottom) + p));
            Invalidate(Rectangle.FromLTRB(Math.Min(a.Left, b.Left) - p, top, Math.Max(a.Left, b.Left) + p, bot));
            Invalidate(Rectangle.FromLTRB(Math.Min(a.Right, b.Right) - p, top, Math.Max(a.Right, b.Right) + p, bot));
            InvalidateFrame(a, false); InvalidateFrame(b, false);
        }

        /// The size tag sits just above (or inside) the box's top-left corner.
        void InvalidateFrame(Rectangle r, bool unused) {
            if (r == Rectangle.Empty) return;
            Invalidate(new Rectangle(r.X - 2, r.Y - 34, 130, 34));
            Invalidate(new Rectangle(r.X - 2, r.Y, 130, 34));
        }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Right) { Cancel(); return; }
            _dragging = true; _start = _cur = e.Location; InvalidateChanges();
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            if (e.Location == _cur) return;
            _cur = e.Location;
            if (!_dragging) {
                var v = ToVirtual(e.Location);
                var hit = _windows.FirstOrDefault(kv => kv.Key.Contains(v));
                _hover = hit.Key;
                SelectionLabel = hit.Value;
            }
            InvalidateChanges();
        }

        protected override void OnMouseUp(MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            _dragging = false;
            var dragRect = Normalize(_start, _cur);

            // A click without a real drag means "take the window I clicked on".
            if (dragRect.Width < 5 || dragRect.Height < 5) {
                if (_hover != Rectangle.Empty) { Selection = _hover; Close(); }
                return;
            }
            Selection = new Rectangle(dragRect.X + _v.X, dragRect.Y + _v.Y, dragRect.Width, dragRect.Height);
            SelectionLabel = "region";
            Close();
        }

        void Cancel() { Selection = Rectangle.Empty; SelectionLabel = null; Close(); }

        protected override void OnKeyDown(KeyEventArgs e) {
            if (e.KeyCode == Keys.Escape) Cancel();
            base.OnKeyDown(e);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { /* OnPaint covers every pixel */ }

        protected override void OnPaint(PaintEventArgs e) {
            var clip = e.ClipRectangle;
            var active = Active();
            var g = e.Graphics;

            // 1) Pixels: dimmed everywhere in the clip, bright inside the active box.
            IntPtr hdc = g.GetHdc();
            try {
                BitBlt(hdc, clip.X, clip.Y, clip.Width, clip.Height, _dimDC, clip.X, clip.Y, SRCCOPY);
                if (active != Rectangle.Empty) {
                    var b = Rectangle.Intersect(active, clip);
                    if (b.Width > 0 && b.Height > 0)
                        BitBlt(hdc, b.X, b.Y, b.Width, b.Height, _brightDC, b.X, b.Y, SRCCOPY);
                }
            } finally { g.ReleaseHdc(hdc); }

            // 2) Small decorations, no anti-aliasing.
            g.SmoothingMode = SmoothingMode.None;

            if (active != Rectangle.Empty) {
                g.DrawRectangle(_boxPen, active.X, active.Y, Math.Max(1, active.Width - 1), Math.Max(1, active.Height - 1));
                DrawSizeTag(g, active);
            }

            if (clip.IntersectsWith(DecoRect())) DrawMagnifier(g);
            if (_hintRect == Rectangle.Empty || clip.IntersectsWith(_hintRect)) DrawHint(g);
        }

        /// A zoomed inset under the cursor with a crosshair and the pixel coordinate.
        /// Selecting a border exactly is guesswork without it - one pixel of slop shows
        /// up as a grey line down the edge of every screenshot.
        void DrawMagnifier(Graphics g) {
            int src = MagBox / MagZoom;                 // source pixels sampled
            var c = _cur;
            if (c.X < 0 || c.Y < 0 || c.X >= _desktop.Width || c.Y >= _desktop.Height) return;

            var dest = MagRect();
            var from = new Rectangle(c.X - src / 2, c.Y - src / 2, src, src);

            var oldInterp = g.InterpolationMode;
            var oldOffset = g.PixelOffsetMode;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(_desktop, dest, from, GraphicsUnit.Pixel);
            g.InterpolationMode = oldInterp;
            g.PixelOffsetMode = oldOffset;

            g.DrawRectangle(_framePen, dest);
            g.DrawLine(_crossPen, dest.X, dest.Y + MagBox / 2, dest.Right, dest.Y + MagBox / 2);
            g.DrawLine(_crossPen, dest.X + MagBox / 2, dest.Y, dest.X + MagBox / 2, dest.Bottom);

            var v = ToVirtual(c);
            string txt = v.X + ", " + v.Y;
            var sz = TextRenderer.MeasureText(txt, _tagFont);
            g.FillRectangle(_tagBack, dest.X, dest.Bottom + 3, sz.Width + 10, sz.Height + 4);
            TextRenderer.DrawText(g, txt, _tagFont, new Point(dest.X + 5, dest.Bottom + 5), Color.White);
        }

        void DrawSizeTag(Graphics g, Rectangle r) {
            string txt = r.Width + " x " + r.Height;
            var sz = TextRenderer.MeasureText(txt, _tagFont);
            int x = r.X, y = r.Y - sz.Height - 8;
            if (y < 2) y = r.Y + 6;
            g.FillRectangle(_tagBack, x, y, sz.Width + 12, sz.Height + 6);
            TextRenderer.DrawText(g, txt, _tagFont, new Point(x + 6, y + 3), Color.White);
        }

        void DrawHint(Graphics g) {
            const string hint = "Drag to select  ·  click a window to snap to it  ·  Esc or right-click to cancel";
            var sz = TextRenderer.MeasureText(hint, _hintFont);
            var scr = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            int cx = scr.X - _v.X + (scr.Width - sz.Width) / 2;
            _hintRect = new Rectangle(cx - 14, 26, sz.Width + 28, sz.Height + 14);
            g.FillRectangle(_tagBack, _hintRect);
            TextRenderer.DrawText(g, hint, _hintFont, new Point(cx, 33), Color.White);
        }

        protected override void Dispose(bool disposing) {
            FreeGdiCopies();
            if (disposing) {
                _tagFont.Dispose(); _hintFont.Dispose(); _tagBack.Dispose();
                _boxPen.Dispose(); _crossPen.Dispose(); _framePen.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnFormClosed(FormClosedEventArgs e) { base.OnFormClosed(e); }
    }

    // ---------------------------------------------------------------------------------

    public class BufferedPanel : Panel {
        public BufferedPanel() {
            DoubleBuffered = true;
            ResizeRedraw = true;
            AutoScroll = true;
            TabStop = true;
            // Selectable so the panel can take focus and therefore receive Ctrl+wheel.
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.UserPaint | ControlStyles.Selectable, true);
        }
    }

    public enum Tool { Select, Arrow, Box, Highlight, Badge, Text, Redact, Crop }

    /// Toolbar icons, drawn rather than shipped. Text-only buttons make a 20-item strip
    /// impossible to scan; these give each tool a shape you learn the position of.
    public static class Glyph {
        const int S = 16;

        public static Bitmap Make(string kind, Color accent) {
            var b = new Bitmap(S, S, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var ink = new Pen(Color.FromArgb(235, 60, 62, 66), 1.6f))
                using (var fill = new SolidBrush(accent))
                using (var inkBrush = new SolidBrush(Color.FromArgb(235, 60, 62, 66))) {
                    switch (kind) {
                        case "select": {
                            var pts = new[] { new PointF(4,2), new PointF(4,13), new PointF(7,10),
                                              new PointF(9,14), new PointF(11,13), new PointF(9,9), new PointF(13,9) };
                            g.FillPolygon(inkBrush, pts);
                            break;
                        }
                        case "arrow":
                            using (var p = new Pen(accent, 2.2f)) {
                                p.StartCap = LineCap.Round;
                                p.CustomEndCap = new AdjustableArrowCap(2.4f, 2.8f, true);
                                g.DrawLine(p, 3f, 13f, 12f, 4f);
                            }
                            break;
                        case "box":
                            using (var p = new Pen(accent, 1.8f)) g.DrawRectangle(p, 2.5f, 3.5f, 11f, 9f);
                            break;
                        case "highlight":
                            using (var hb = new SolidBrush(Color.FromArgb(150, 255, 214, 0)))
                                g.FillRectangle(hb, 2f, 5f, 12f, 6f);
                            g.DrawLine(ink, 2f, 12.5f, 14f, 12.5f);
                            break;
                        case "badge":
                            g.FillEllipse(fill, 2f, 2f, 12f, 12f);
                            using (var f = new Font("Segoe UI", 8f, FontStyle.Bold, GraphicsUnit.Pixel))
                            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                                g.DrawString("1", f, Brushes.White, new RectangleF(2, 2, 12, 12), fmt);
                            break;
                        case "text":
                            using (var f = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                                g.DrawString("T", f, inkBrush, 3f, 1f);
                            break;
                        case "redact":
                            using (var db = new SolidBrush(Color.FromArgb(255, 26, 26, 26)))
                                g.FillRectangle(db, 2f, 5f, 12f, 6f);
                            break;
                        case "crop": {
                            using (var p = new Pen(Color.FromArgb(235, 60, 62, 66), 1.6f)) {
                                g.DrawLine(p, 5f, 1f, 5f, 11f);
                                g.DrawLine(p, 1f, 5f, 11f, 5f);
                                g.DrawLine(p, 11f, 5f, 11f, 15f);
                                g.DrawLine(p, 5f, 11f, 15f, 11f);
                            }
                            break;
                        }
                        case "undo":
                            using (var p = new Pen(Color.FromArgb(235, 60, 62, 66), 1.8f)) {
                                p.CustomEndCap = new AdjustableArrowCap(2.2f, 2.4f, true);
                                g.DrawArc(p, 2.5f, 4f, 11f, 9f, 200, -200);
                            }
                            break;
                        case "delete":
                            using (var p = new Pen(Color.FromArgb(230, 190, 40, 40), 2f)) {
                                g.DrawLine(p, 4f, 4f, 12f, 12f);
                                g.DrawLine(p, 12f, 4f, 4f, 12f);
                            }
                            break;
                        case "copy":
                            // The old two-hairline-rectangles version disappeared on the
                            // toolbar. Solid back sheet in the accent colour, white front
                            // sheet over it - reads at a glance and at 16px.
                            using (var back = new SolidBrush(accent))
                            using (var white = new SolidBrush(Color.White))
                            using (var edge = new Pen(accent, 1.6f)) {
                                g.FillRectangle(back, 1f, 1f, 9f, 11f);
                                g.FillRectangle(white, 5f, 4f, 10f, 11f);
                                g.DrawRectangle(edge, 5f, 4f, 10f, 11f);
                            }
                            break;
                        case "swatch":
                            g.FillRectangle(fill, 1f, 3f, 14f, 10f);
                            using (var p = new Pen(Color.FromArgb(120, 0, 0, 0), 1f))
                                g.DrawRectangle(p, 1f, 3f, 14f, 10f);
                            break;
                    }
                }
            }
            return b;
        }
    }

    /// The annotation editor. Holds the working (unannotated) bitmap plus a list of
    /// annotations; the preview is regenerated by Renderer on every paint.
    public class EditorForm : Form {

        class Snapshot {
            public string Json;
            public Bitmap Image;    // only set for operations that change the pixels (crop)
        }

        readonly Style _style;
        readonly SaveOptions _save;
        readonly string _source;
        string _slug;

        Bitmap _working;            // unannotated pixels
        Bitmap _base;               // _working + redactions, full resolution (cache)
        Bitmap _display;            // _base scaled to _zoom (cache)
        bool _baseDirty = true, _displayDirty = true;

        // Live caption-band preview. The strip is the REAL one from Renderer.BandStrip,
        // rendered at the width the export will use, then drawn scaled to match the
        // zoomed image - so its proportions and line wrapping are what you will get.
        Bitmap _bandStrip;
        string _bandKey = null;     // cache key: text + export width + position
        string _bandPos = null;     // last safely-resolved position, null when off/invalid
        int _peekStep;
        const string BandErrorKey = "!bandconfigerror";

        readonly List<Ann> _anns = new List<Ann>();
        readonly List<Snapshot> _undo = new List<Snapshot>();
        string[] _loadProblems = new string[0];

        Tool _tool = Tool.Select;
        string _color = null;                // null = use the style default
        string _redactMode = "solid";
        double _zoom = 1.0;

        Ann _selected, _draft;
        Point _dragStartImg;
        RectangleF _dragOrigBounds;
        int _handle = -1;                    // -1 none, 0..7 rect handles, 8/9 arrow ends
        bool _moving;

        BufferedPanel _canvas;
        ToolStrip _bar;
        StatusStrip _status;
        ToolStripStatusLabel _statusText, _statusZoom;
        ToolStripButton _bSelect, _bArrow, _bBox, _bHigh, _bBadge, _bText, _bRedact, _bCrop;
        ToolStripButton _bColor;
        ToolStripComboBox _cbRedact;
        ToolStripTextBox _tbName;
        ToolStripComboBox _cbThick;
        ToolStripLabel _lblRedact;
        bool _sticky;
        EditorState _state = new EditorState();
        float _width;                        // 0 = use the theme default

        public SaveResult LastSave { get; private set; }

        public EditorForm(Bitmap working, IEnumerable<Ann> anns, Style style,
                          SaveOptions save, string slug, string source) {
            _working = working;
            _style = style ?? Style.Defaults();
            _save = save ?? new SaveOptions();
            _slug = slug;
            _source = source ?? "";
            // A damaged sidecar should cost you the broken annotation, not the whole image.
            string[] problems;
            _anns.AddRange(Renderer.KeepValid(anns, out problems).Select(a => a.Clone()));
            _loadProblems = problems;
            _redactMode = string.IsNullOrWhiteSpace(_style.RedactMode) ? "solid" : _style.RedactMode;

            // Last-used markup choices, so they survive closing the editor.
            _state = EditorState.Load();
            if (!string.IsNullOrWhiteSpace(_state.Color)) _color = _state.Color;
            if (_state.Width > 0) _width = _state.Width;
            // The redaction mode is deliberately not remembered: each session starts from the configured (solid) one.
            // Read once: the band preview must not hit the filesystem on every paint.
            _peekStep = Exporter.PeekStep(_save);

            BuildUi();
            ZoomToFit();
            if (_loadProblems.Length > 0)
                SetStatus("Skipped " + _loadProblems.Length + " unusable annotation(s) from the sidecar: "
                          + _loadProblems[0]);
        }

        // --- construction ---------------------------------------------------------

        void BuildUi() {
            Text = App.Name + " - " + (string.IsNullOrWhiteSpace(_slug) ? "capture" : _slug);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1180, 800);
            KeyPreview = true;
            Icon = TrayContext.MakeIcon();

            _bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(4, 2, 4, 2) };

            _bSelect = ToolButton("Select", "Move and resize existing annotations  (V)", Tool.Select);
            _bArrow  = ToolButton("Arrow",  "Drag from the tail to the arrowhead  (A)", Tool.Arrow);
            _bBox    = ToolButton("Box",    "Outline a region  (B)", Tool.Box);
            _bHigh   = ToolButton("Mark",   "Translucent highlighter  (H)", Tool.Highlight);
            _bBadge  = ToolButton("Badge",  "Numbered step marker, auto-increments  (N)", Tool.Badge);
            _bText   = ToolButton("Text",   "Text callout  (T)", Tool.Text);
            _bRedact = ToolButton("Redact", "Hide sensitive pixels  (R)", Tool.Redact);
            _bCrop   = ToolButton("Crop",   "Crop the image  (C)", Tool.Crop);

            _cbRedact = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 96,
                                                ToolTipText = "Redaction mode. Only 'solid' is safe for secrets." };
            _cbRedact.Items.AddRange(new object[] { "solid", "pixelate", "blur" });
            _cbRedact.SelectedItem = _redactMode;
            _cbRedact.SelectedIndexChanged += (s, e) => {
                _redactMode = (string)_cbRedact.SelectedItem;
                // Picking a weaker mode applies to the next box only; an existing redaction can only be made solid.
                if (_selected != null && _selected.IsRedact && _redactMode == "solid") {
                    PushUndo(null); _selected.mode = _redactMode; MarkBaseDirty(); Redraw();
                }
                RefreshStyleControls();
                SetStatus(_redactMode == "solid"
                    ? "Solid redaction - safe for passwords and tokens."
                    : "'" + _redactMode + "' is cosmetic only - not safe for secrets.");
            };

            _bColor = new ToolStripButton("Colour") { ToolTipText = "Colour for new annotations" };
            _bColor.Click += (s, e) => PickColour();

            var bUndo   = new ToolStripButton("Undo")    { ToolTipText = "Ctrl+Z" };
            var bDelete = new ToolStripButton("Delete")  { ToolTipText = "Delete the selected annotation  (Del)" };
            var bFit    = new ToolStripButton("Fit")     { ToolTipText = "Zoom to fit" };
            var b100    = new ToolStripButton("100%")    { ToolTipText = "Actual size" };
            var bCopy   = new ToolStripButton("Copy")    { ToolTipText = "Copy the rendered image to the clipboard  (Ctrl+C)" };
            var bSave   = new ToolStripButton("Save")    { ToolTipText = "Save using the active profile  (Ctrl+S)" };
            var bSaveAs = new ToolStripButton("Save As") { ToolTipText = "Choose a path" };

            bUndo.Click   += (s, e) => Undo();
            bDelete.Click += (s, e) => DeleteSelected();
            bFit.Click    += (s, e) => { ZoomToFit(); Redraw(); };
            b100.Click    += (s, e) => { SetZoom(1.0); Redraw(); };
            bCopy.Click   += (s, e) => CopyToClipboard();
            bSave.Click   += (s, e) => DoSave(false);
            bSaveAs.Click += (s, e) => DoSave(true);

            // Names the capture: becomes the filename slug, the sidecar caption and the
            // steps.md heading. Without it the only name a capture can have is an
            // auto-slug like "window" or "region".
            _tbName = new ToolStripTextBox {
                Width = 200,
                ToolTipText = "Name for this capture, e.g. \"SSMS - Restore DB\". Becomes the filename and the caption."
            };
            _tbName.Text = string.IsNullOrWhiteSpace(_save.Caption) ? (_slug ?? "") : _save.Caption;
            // Live band preview: retype the name, watch the strip re-wrap as you go.
            _tbName.TextChanged += (s, e) => { InvalidateBand(); Redraw(); };

            // Grouped, not one undifferentiated row: tools, then style, then edit, then
            // view, with output pushed to the right and Save visually primary.
            _lblRedact = new ToolStripLabel("solid") { ToolTipText = "Redaction mode" };
            _cbThick = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 76,
                                               ToolTipText = "Line thickness for new annotations" };
            _cbThick.Items.AddRange(new object[] { "Thin", "Medium", "Thick", "Heavy" });
            _cbThick.SelectedIndex = _width <= 0 ? 1 : (_width < 4 ? 0 : (_width < 9 ? 2 : 3));
            _cbThick.SelectedIndexChanged += (s, e) => {
                _width = new[] { 2.5f, 0f, 7f, 11f }[_cbThick.SelectedIndex];   // 0 = theme default
                if (_selected != null && !_selected.IsRedact) {
                    PushUndo(null); _selected.width = _width; Redraw();
                }
                PersistState();
            };

            bUndo.Image = Glyph.Make("undo", Color.Gray);   bUndo.DisplayStyle = ToolStripItemDisplayStyle.Image;
            bDelete.Image = Glyph.Make("delete", Color.Gray); bDelete.DisplayStyle = ToolStripItemDisplayStyle.Image;
            bCopy.Image = Glyph.Make("copy", Color.FromArgb(21, 128, 61));
            bCopy.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
            bCopy.ImageScaling = ToolStripItemImageScaling.None;
            bCopy.ToolTipText = "Copy the finished image to the clipboard  (Ctrl+C)";

            bSave.Font = new Font(bSave.Font, FontStyle.Bold);
            bSave.BackColor = Color.FromArgb(16, 110, 60);
            bSave.ForeColor = Color.White;

            // Copy comes first, hard left: it is the most-used action in the whole editor
            // (grab, mark up, paste into Outlook) and does not belong buried on the right
            // with the save controls.
            _bar.Items.AddRange(new ToolStripItem[] {
                bCopy, new ToolStripSeparator(),
                _bSelect, _bArrow, _bBox, _bHigh, _bBadge, _bText, _bRedact, _bCrop,
                new ToolStripSeparator(), _bColor, _cbThick,
                new ToolStripSeparator(), _lblRedact, _cbRedact,
                new ToolStripSeparator(), bUndo, bDelete,
                new ToolStripSeparator(), bFit, b100 });

            // Right-aligned output group.
            foreach (var it in new ToolStripItem[] { bSaveAs, bSave, _tbName, new ToolStripLabel("Name:") }) {
                it.Alignment = ToolStripItemAlignment.Right;
                _bar.Items.Add(it);
            }
            RefreshStyleControls();

            _canvas = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(48, 48, 50) };
            _canvas.Paint      += CanvasPaint;
            _canvas.MouseDown  += CanvasMouseDown;
            _canvas.MouseMove  += CanvasMouseMove;
            _canvas.MouseUp    += CanvasMouseUp;
            _canvas.MouseWheel += CanvasWheel;
            _canvas.Resize     += (s, e) => { _displayDirty = true; Redraw(); };

            _status = new StatusStrip();
            _statusText = new ToolStripStatusLabel("Drag with a tool to draw. Select to move or resize.") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            _statusZoom = new ToolStripStatusLabel("100%");
            _status.Items.AddRange(new ToolStripItem[] { _statusText, _statusZoom });

            Controls.Add(_canvas);
            Controls.Add(_bar);
            Controls.Add(_status);
            SelectTool(Tool.Select);
        }

        ToolStripButton ToolButton(string text, string tip, Tool tool) {
            var b = new ToolStripButton(text) {
                ToolTipText = tip + "   (double-click to keep the tool active)",
                CheckOnClick = false,
                Image = Glyph.Make(tool.ToString().ToLowerInvariant(), Renderer.Parse(_color ?? _style.ArrowColor, 1f)),
                DisplayStyle = ToolStripItemDisplayStyle.Image,
                ImageScaling = ToolStripItemImageScaling.None
            };
            // Single click = use it once and fall back to Select; double click sticks,
            // which is what you want when placing five badges in a row.
            b.Click += (s, e) => SelectTool(tool);
            b.DoubleClick += (s, e) => { SelectTool(tool); _sticky = true; SetStatus(tool + " stays active. Esc or pick another tool to stop."); };
            return b;
        }

        /// Keeps the colour swatch and the tool glyphs showing the colour actually in use.
        void RefreshStyleControls() {
            var c = Renderer.Parse(_color ?? _style.ArrowColor, 1f);
            if (_bColor != null) {
                _bColor.Image = Glyph.Make("swatch", c);
                _bColor.DisplayStyle = ToolStripItemDisplayStyle.Image;
                _bColor.ImageScaling = ToolStripItemImageScaling.None;
                _bColor.ToolTipText = "Colour for new annotations (" +
                    (_color ?? _style.ArrowColor) + ")";
            }
            foreach (var pair in new[] {
                new KeyValuePair<ToolStripButton, Tool>(_bArrow, Tool.Arrow),
                new KeyValuePair<ToolStripButton, Tool>(_bBox, Tool.Box),
                new KeyValuePair<ToolStripButton, Tool>(_bBadge, Tool.Badge) })
                if (pair.Key != null) pair.Key.Image = Glyph.Make(pair.Value.ToString().ToLowerInvariant(), c);

            if (_lblRedact != null) {
                bool safe = string.Equals(_redactMode, "solid", StringComparison.OrdinalIgnoreCase);
                _lblRedact.Text = safe ? "solid — safe" : _redactMode + " — cosmetic";
                _lblRedact.ForeColor = safe ? Color.FromArgb(16, 110, 60) : Color.FromArgb(176, 96, 0);
                _lblRedact.Font = new Font(_lblRedact.Font, safe ? FontStyle.Regular : FontStyle.Bold);
                // Only relevant while redacting; hidden the rest of the time so the strip
                // is not carrying a control you cannot act on.
                bool show = _tool == Tool.Redact || (_selected != null && _selected.IsRedact);
                _lblRedact.Visible = show;
                _cbRedact.Visible = show;
            }
            PersistState();
        }

        void SelectTool(Tool t) {
            if (t != _tool) _sticky = false;
            _tool = t;
            foreach (var pair in new[] {
                new KeyValuePair<ToolStripButton, Tool>(_bSelect, Tool.Select),
                new KeyValuePair<ToolStripButton, Tool>(_bArrow, Tool.Arrow),
                new KeyValuePair<ToolStripButton, Tool>(_bBox, Tool.Box),
                new KeyValuePair<ToolStripButton, Tool>(_bHigh, Tool.Highlight),
                new KeyValuePair<ToolStripButton, Tool>(_bBadge, Tool.Badge),
                new KeyValuePair<ToolStripButton, Tool>(_bText, Tool.Text),
                new KeyValuePair<ToolStripButton, Tool>(_bRedact, Tool.Redact),
                new KeyValuePair<ToolStripButton, Tool>(_bCrop, Tool.Crop) })
                pair.Key.Checked = (pair.Value == t);

            if (t != Tool.Select) { _selected = null; }
            _canvas.Cursor = t == Tool.Select ? Cursors.Default : Cursors.Cross;
            RefreshStyleControls();
            Redraw();
        }

        void PickColour() {
            using (var d = new ColorDialog { FullOpen = true,
                       Color = Renderer.Parse(_color ?? _style.ArrowColor, 1f) }) {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                _color = "#" + d.Color.R.ToString("X2") + d.Color.G.ToString("X2") + d.Color.B.ToString("X2");
                if (_selected != null) { PushUndo(null); _selected.color = _color; MarkBaseDirty(); }
                RefreshStyleControls();
                Redraw();
            }
        }

        // --- caches ---------------------------------------------------------------

        void MarkBaseDirty() { _baseDirty = true; _displayDirty = true; }

        // Clears the error state too, so fixing the position at runtime recovers.
        void InvalidateBand() { _bandKey = null; }

        void PersistState() {
            _state.Color = _color; _state.Width = _width; _state.RedactMode = null;
            _state.Save();
        }

        Bitmap BaseImage() {
            if (_base == null || _baseDirty) {
                if (_base != null) _base.Dispose();
                _base = new Bitmap(_working.Width, _working.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(_base)) {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImage(_working, new Rectangle(0, 0, _working.Width, _working.Height));
                }
                Renderer.ApplyRedactions(_base, _anns, _style);
                _baseDirty = false;
                _displayDirty = true;
            }
            return _base;
        }

        Bitmap DisplayImage() {
            var b = BaseImage();
            int w = Math.Max(1, (int)Math.Round(b.Width * _zoom));
            int h = Math.Max(1, (int)Math.Round(b.Height * _zoom));
            if (_display == null || _displayDirty || _display.Width != w || _display.Height != h) {
                if (_display != null) _display.Dispose();
                _display = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(_display)) {
                    Renderer.Configure(g);
                    g.DrawImage(b, new Rectangle(0, 0, w, h));
                }
                _displayDirty = false;
            }
            // Scroll extent has to include the band, or a top band pushes the bottom of
            // the screenshot out of reach. Only assign on a real change: this runs inside
            // the paint path, and re-setting AutoScrollMinSize invalidates the control.
            var extent = new Size(_display.Width, _display.Height + BandDisplayHeight());
            if (_canvas.AutoScrollMinSize != extent) _canvas.AutoScrollMinSize = extent;
            return _display;
        }

        void Redraw() { _canvas.Invalidate(); }

        // --- caption band preview ---------------------------------------------------

        /// The width the exported image will have, which is what the band is rendered at
        /// and therefore what decides where a long caption wraps.
        int ExportWidth() {
            return (_save.MaxWidth > 0 && _working.Width > _save.MaxWidth) ? _save.MaxWidth : _working.Width;
        }

        string CurrentBandText() {
            string name = _tbName == null || _tbName.Text == null ? "" : _tbName.Text.Trim();
            string caption = name.Length > 0 ? name : (_save.Caption ?? "");
            var probe = new SaveOptions { Caption = caption, Series = _save.Series };
            return Exporter.BandText(probe, _style, _peekStep);
        }

        /// Rebuilt only when the caption, the export width or the position changes -
        /// not on every paint.
        ///
        /// This sits on the paint path AND on every coordinate conversion, so it must
        /// never throw: a bad BandPosition in config.json degrades to "no band" with a
        /// message, rather than throwing out of a mouse-move handler.
        Bitmap BandStrip() {
            string pos;
            try { pos = Renderer.BandPos(_style); }
            catch (Exception ex) {
                if (_bandKey != BandErrorKey) {         // report once, not once per paint
                    SetStatus(ex.Message);
                    _bandKey = BandErrorKey;
                    if (_bandStrip != null) { _bandStrip.Dispose(); _bandStrip = null; }
                }
                _bandPos = null;
                return null;
            }
            _bandPos = pos;
            if (pos == null) return null;

            string text = CurrentBandText();
            int w = ExportWidth();
            string key = pos + "|" + w + "|" + text;
            if (key != _bandKey) {
                if (_bandStrip != null) { _bandStrip.Dispose(); _bandStrip = null; }
                _bandStrip = Renderer.BandStrip(w, text, _style);
                _bandKey = key;
            }
            return _bandStrip;
        }

        /// Band height in canvas pixels: the real strip scaled the same way the image is.
        int BandDisplayHeight() {
            var strip = BandStrip();
            if (strip == null) return 0;
            double scale = (_working.Width * _zoom) / (double)strip.Width;
            return Math.Max(1, (int)Math.Round(strip.Height * scale));
        }

        /// How far down the screenshot sits inside the canvas - zero unless a top band
        /// is pushing it down. Every coordinate conversion has to account for this.
        int ImageOffsetY() {
            int h = BandDisplayHeight();               // also refreshes _bandPos
            return _bandPos == "top" ? h : 0;
        }

        void SetStatus(string s) { _statusText.Text = s; }

        void SetZoom(double z) {
            _zoom = Math.Max(0.05, Math.Min(8.0, z));
            _displayDirty = true;
            _statusZoom.Text = Math.Round(_zoom * 100) + "%";
        }

        void ZoomToFit() {
            int cw = Math.Max(50, _canvas == null ? 1100 : _canvas.ClientSize.Width - 4);
            int ch = Math.Max(50, _canvas == null ? 700 : _canvas.ClientSize.Height - 4);
            // Fit the band too, otherwise "Fit" leaves part of the image off-screen.
            double stripH = 0;
            var strip = BandStrip();
            if (strip != null) stripH = strip.Height * (_working.Width / (double)strip.Width);
            double z = Math.Min(cw / (double)_working.Width, ch / (_working.Height + stripH));
            SetZoom(Math.Min(1.0, z));
        }

        // --- coordinate mapping ----------------------------------------------------

        // Annotation coordinates stay in IMAGE space; the band only shifts where the
        // image is drawn, so the offset is applied here and nowhere else.
        PointF ToImage(Point canvasPt) {
            var o = _canvas.AutoScrollPosition;
            int dy = ImageOffsetY();
            return new PointF((float)((canvasPt.X - o.X) / _zoom), (float)((canvasPt.Y - o.Y - dy) / _zoom));
        }

        Point ToCanvas(PointF imagePt) {
            var o = _canvas.AutoScrollPosition;
            int dy = ImageOffsetY();
            return new Point((int)Math.Round(imagePt.X * _zoom) + o.X,
                             (int)Math.Round(imagePt.Y * _zoom) + o.Y + dy);
        }

        // --- painting ---------------------------------------------------------------

        void CanvasPaint(object sender, PaintEventArgs e) {
            var g = e.Graphics;
            var img = DisplayImage();
            var o = _canvas.AutoScrollPosition;

            // The band is part of the canvas, not an overlay: it sits above or below the
            // screenshot exactly as it will in the saved file.
            var strip = BandStrip();
            int bandH = BandDisplayHeight();
            int dy = ImageOffsetY();

            if (strip != null) {
                int bandY = (dy > 0) ? o.Y : o.Y + img.Height;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(strip, new Rectangle(o.X, bandY, img.Width, bandH));
            }

            g.DrawImage(img, o.X, o.Y + dy, img.Width, img.Height);

            var saved = g.Save();
            g.TranslateTransform(o.X, o.Y + dy);
            g.ScaleTransform((float)_zoom, (float)_zoom);
            Renderer.Configure(g);
            Renderer.DrawVectors(g, _anns, _style, BaseImage());
            if (_draft != null) {
                if (_draft.IsRedact) DrawDraftRedact(g, _draft);
                else Renderer.Draw(g, _draft, _style);
            }
            g.Restore(saved);

            if (_selected != null) DrawHandles(g, _selected);
        }

        // A redact draft is drawn as an outline: the real thing is destructive and only
        // gets applied once the drag finishes.
        void DrawDraftRedact(Graphics g, Ann a) {
            var r = new RectangleF(a.rect[0], a.rect[1], a.rect[2], a.rect[3]);
            using (var brush = new SolidBrush(Color.FromArgb(140, 17, 17, 17)))
            using (var pen = new Pen(Color.White, (float)(1.5 / _zoom)) { DashStyle = DashStyle.Dash }) {
                g.FillRectangle(brush, r);
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
        }

        RectangleF[] HandleRects(Ann a) {
            const int hs = 8;
            if (string.Equals(a.type, "arrow", StringComparison.OrdinalIgnoreCase)) {
                var p1 = ToCanvas(new PointF(a.from[0], a.from[1]));
                var p2 = ToCanvas(new PointF(a.to[0], a.to[1]));
                return new[] {
                    new RectangleF(p1.X - hs / 2f, p1.Y - hs / 2f, hs, hs),
                    new RectangleF(p2.X - hs / 2f, p2.Y - hs / 2f, hs, hs) };
            }
            var b = Renderer.Bounds(a, _style);
            var tl = ToCanvas(new PointF(b.Left, b.Top));
            var br = ToCanvas(new PointF(b.Right, b.Bottom));
            float x0 = tl.X, y0 = tl.Y, x1 = br.X, y1 = br.Y, mx = (x0 + x1) / 2, my = (y0 + y1) / 2;
            var pts = new[] { new PointF(x0,y0), new PointF(mx,y0), new PointF(x1,y0),
                              new PointF(x1,my), new PointF(x1,y1), new PointF(mx,y1),
                              new PointF(x0,y1), new PointF(x0,my) };
            return pts.Select(p => new RectangleF(p.X - hs / 2f, p.Y - hs / 2f, hs, hs)).ToArray();
        }

        void DrawHandles(Graphics g, Ann a) {
            var b = Renderer.Bounds(a, _style);
            var tl = ToCanvas(new PointF(b.Left, b.Top));
            var br = ToCanvas(new PointF(b.Right, b.Bottom));
            using (var pen = new Pen(Color.FromArgb(220, 30, 144, 255), 1f) { DashStyle = DashStyle.Dash })
                g.DrawRectangle(pen, tl.X, tl.Y, br.X - tl.X, br.Y - tl.Y);
            using (var fill = new SolidBrush(Color.White))
            using (var edge = new Pen(Color.FromArgb(30, 144, 255), 1.5f))
                foreach (var h in HandleRects(a)) { g.FillRectangle(fill, h); g.DrawRectangle(edge, h.X, h.Y, h.Width, h.Height); }
        }

        // --- undo -------------------------------------------------------------------

        void PushUndo(Bitmap imageBefore) {
            _undo.Add(new Snapshot { Json = Renderer.ToJson(_anns), Image = imageBefore });
            if (_undo.Count > 25) {
                var drop = _undo[0];
                if (drop.Image != null) drop.Image.Dispose();
                _undo.RemoveAt(0);
            }
        }

        void Undo() {
            if (_undo.Count == 0) { SetStatus("Nothing to undo."); return; }
            var snap = _undo[_undo.Count - 1];
            _undo.RemoveAt(_undo.Count - 1);

            _anns.Clear();
            _anns.AddRange(Renderer.FromJson(snap.Json));
            if (snap.Image != null) {
                if (_working != null) _working.Dispose();
                _working = snap.Image;
                ZoomToFit();
            }
            _selected = null;
            MarkBaseDirty();
            Redraw();
            SetStatus("Undone.");
        }

        void DeleteSelected() {
            if (_selected == null) { SetStatus("Nothing selected."); return; }
            PushUndo(null);
            _anns.Remove(_selected);
            _selected = null;
            MarkBaseDirty();
            Redraw();
        }

        // --- mouse -------------------------------------------------------------------

        /// Right-click an annotation: the actions you reach for mid-markup, without
        /// hunting the toolbar. Z-order is list order - last drawn is on top.
        void ShowAnnotationMenu(Point at) {
            var p = ToImage(at);
            var hit = Enumerable.Reverse(_anns).FirstOrDefault(a => Renderer.HitTest(a, p, _style));
            if (hit == null) return;
            _selected = hit;
            Redraw();

            var m = new ContextMenuStrip();
            m.Items.Add("Delete", null, (s, e) => DeleteSelected());
            m.Items.Add("Duplicate", null, (s, e) => {
                PushUndo(null);
                var copy = hit.Clone();
                Renderer.OffsetAnnotations(new[] { copy }, 12, 12);
                _anns.Add(copy); _selected = copy;
                if (copy.IsRedact) MarkBaseDirty();
                Redraw();
            });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Bring to front", null, (s, e) => {
                PushUndo(null); _anns.Remove(hit); _anns.Add(hit); MarkBaseDirty(); Redraw();
            });
            m.Items.Add("Send to back", null, (s, e) => {
                PushUndo(null); _anns.Remove(hit); _anns.Insert(0, hit); MarkBaseDirty(); Redraw();
            });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Colour…", null, (s, e) => { _selected = hit; PickColour(); });
            m.Show(_canvas, at);
        }

        void CanvasMouseDown(object sender, MouseEventArgs e) {
            _canvas.Focus();
            if (e.Button == MouseButtons.Right) { ShowAnnotationMenu(e.Location); return; }
            if (e.Button != MouseButtons.Left) return;
            var p = ToImage(e.Location);

            if (_tool == Tool.Select) {
                if (_selected != null) {
                    var handles = HandleRects(_selected);
                    for (int i = 0; i < handles.Length; i++)
                        if (handles[i].Contains(e.Location)) {
                            _handle = string.Equals(_selected.type, "arrow", StringComparison.OrdinalIgnoreCase) ? 8 + i : i;
                            _dragOrigBounds = Renderer.Bounds(_selected, _style);
                            PushUndo(null);
                            return;
                        }
                }
                // Topmost first: the last drawn is the one visually on top.
                _selected = Enumerable.Reverse(_anns).FirstOrDefault(a => Renderer.HitTest(a, p, _style));
                if (_selected != null) {
                    _moving = true;
                    _dragStartImg = Point.Round(p);
                    _dragOrigBounds = Renderer.Bounds(_selected, _style);
                    PushUndo(null);
                    if (_selected.IsRedact) SetStatus("Moving a redaction re-reveals what was under it - check the result.");
                }
                Redraw();
                return;
            }

            if (_tool == Tool.Badge) {
                PushUndo(null);
                int next = _anns.Count(a => string.Equals(a.type, "badge", StringComparison.OrdinalIgnoreCase)) + 1;
                _anns.Add(new Ann { type = "badge", n = next, at = new[] { p.X, p.Y }, color = _color });
                if (!_sticky) SelectTool(Tool.Select);
                Redraw();
                return;
            }

            if (_tool == Tool.Text) {
                string t = Prompt.Show(this, "Text callout", "Text to place on the image:", "");
                if (string.IsNullOrEmpty(t)) return;
                PushUndo(null);
                // The picked colour becomes the plate; the lettering stays the style default.
                _anns.Add(new Ann { type = "text", at = new[] { p.X, p.Y }, text = t, background = _color });
                if (!_sticky) SelectTool(Tool.Select);
                Redraw();
                return;
            }

            _dragStartImg = Point.Round(p);
            _draft = NewDraft(p);
        }

        Ann NewDraft(PointF p) {
            switch (_tool) {
                case Tool.Arrow:     return new Ann { type = "arrow", from = new[] { p.X, p.Y }, to = new[] { p.X, p.Y }, color = _color, width = _width };
                case Tool.Box:       return new Ann { type = "box", rect = new[] { p.X, p.Y, 0f, 0f }, color = _color, width = _width };
                case Tool.Highlight: return new Ann { type = "highlight", rect = new[] { p.X, p.Y, 0f, 0f }, color = _color };
                case Tool.Redact:    return new Ann { type = "redact", rect = new[] { p.X, p.Y, 0f, 0f }, mode = _redactMode };
                case Tool.Crop:      return new Ann { type = "redact", rect = new[] { p.X, p.Y, 0f, 0f }, mode = "__crop" };
                default:             return null;
            }
        }

        void CanvasMouseMove(object sender, MouseEventArgs e) {
            var p = ToImage(e.Location);

            if (_draft != null) {
                if (string.Equals(_draft.type, "arrow", StringComparison.OrdinalIgnoreCase)) _draft.to = new[] { p.X, p.Y };
                else {
                    var r = RectangleF.FromLTRB(Math.Min(_dragStartImg.X, p.X), Math.Min(_dragStartImg.Y, p.Y),
                                                Math.Max(_dragStartImg.X, p.X), Math.Max(_dragStartImg.Y, p.Y));
                    _draft.rect = new[] { r.X, r.Y, r.Width, r.Height };
                }
                Redraw();
                return;
            }

            if (_handle >= 0 && _selected != null) { ResizeSelected(p); Redraw(); return; }

            if (_moving && _selected != null) {
                float dx = p.X - _dragStartImg.X, dy = p.Y - _dragStartImg.Y;
                Renderer.OffsetAnnotations(new[] { _selected }, dx, dy);
                _dragStartImg = Point.Round(p);
                if (_selected.IsRedact) MarkBaseDirty();
                Redraw();
                return;
            }

            _statusZoom.Text = Math.Round(_zoom * 100) + "%   " + (int)p.X + "," + (int)p.Y;
        }

        void ResizeSelected(PointF p) {
            var a = _selected;
            if (_handle >= 8) {                       // arrow endpoints
                if (_handle == 8) a.from = new[] { p.X, p.Y }; else a.to = new[] { p.X, p.Y };
                return;
            }
            var b = _dragOrigBounds;
            float l = b.Left, t = b.Top, r = b.Right, bo = b.Bottom;
            switch (_handle) {
                case 0: l = p.X; t = p.Y; break;
                case 1: t = p.Y; break;
                case 2: r = p.X; t = p.Y; break;
                case 3: r = p.X; break;
                case 4: r = p.X; bo = p.Y; break;
                case 5: bo = p.Y; break;
                case 6: l = p.X; bo = p.Y; break;
                case 7: l = p.X; break;
            }
            var nr = RectangleF.FromLTRB(Math.Min(l, r), Math.Min(t, bo), Math.Max(l, r), Math.Max(t, bo));
            if (nr.Width < 2 || nr.Height < 2) return;
            Renderer.SetBounds(a, nr, _style);
            if (a.IsRedact) MarkBaseDirty();
        }

        void CanvasMouseUp(object sender, MouseEventArgs e) {
            if (_draft != null) {
                var d = _draft; _draft = null;

                if (d.mode == "__crop") { ApplyCrop(d.rect); return; }

                bool tooSmall = string.Equals(d.type, "arrow", StringComparison.OrdinalIgnoreCase)
                    ? (Math.Abs(d.to[0] - d.from[0]) < 6 && Math.Abs(d.to[1] - d.from[1]) < 6)
                    : (d.rect[2] < 4 || d.rect[3] < 4);
                if (tooSmall) { Redraw(); return; }

                PushUndo(null);
                _anns.Add(d);
                if (d.IsRedact) {
                    MarkBaseDirty();
                    SetStatus(d.mode == "solid"
                        ? "Redacted (solid) - unrecoverable once saved."
                        : "Redacted with '" + d.mode + "' - cosmetic only, not safe for secrets.");
                }
                if (!_sticky) SelectTool(Tool.Select);
                _selected = _sticky ? null : d;
                Redraw();
                return;
            }
            _moving = false;
            _handle = -1;
        }

        void ApplyCrop(float[] rect) {
            var r = Rectangle.Round(new RectangleF(rect[0], rect[1], rect[2], rect[3]));
            // Clip to the image first: annotations move by the corner actually cut, not by where the drag began.
            r.Intersect(new Rectangle(0, 0, _working.Width, _working.Height));
            if (r.Width < 8 || r.Height < 8) { SetStatus("Crop area too small."); Redraw(); return; }

            var before = _working;              // ownership moves into the undo snapshot
            PushUndo(before);
            _working = Renderer.Crop(before, r);
            Renderer.OffsetAnnotations(_anns, -r.X, -r.Y);
            _selected = null;
            MarkBaseDirty();
            ZoomToFit();
            SelectTool(Tool.Select);
            Redraw();
            SetStatus("Cropped to " + _working.Width + " x " + _working.Height + ".");
        }

        void CanvasWheel(object sender, MouseEventArgs e) {
            if ((ModifierKeys & Keys.Control) == 0) return;
            SetZoom(_zoom * (e.Delta > 0 ? 1.15 : 1 / 1.15));
            Redraw();
        }

        // --- commands -----------------------------------------------------------------

        /// The Name box drives both the filename and the caption: "SSMS - Restore DB"
        /// becomes 20260808-142233_ssms-restore-db.png with that text as the caption and
        /// on the caption band.
        void ApplyNameBox() {
            string name = _tbName == null || _tbName.Text == null ? "" : _tbName.Text.Trim();
            if (name.Length == 0) return;
            _slug = name;
            _save.Caption = name;
        }

        void CopyToClipboard() {
            // Goes through Exporter.Compose, exactly as Save does, so what lands on the
            // clipboard is not a different image from what a save would write.
            ApplyNameBox();
            using (var composed = Exporter.Compose(_working, _anns.ToArray(), _save, _style,
                                                   Exporter.PeekStep(_save))) {
                Clipboard.SetImage(composed);
                SetStatus("Copied to the clipboard (" + composed.Width + " x " + composed.Height + ").");
            }
        }

        void DoSave(bool saveAs) {
            string explicitPath = null;
            if (saveAs) {
                using (var d = new SaveFileDialog { Filter = "PNG image|*.png", AddExtension = true,
                           InitialDirectory = _save.OutputDir,
                           FileName = Exporter.Slug(_slug, "shot") + ".png" }) {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    explicitPath = d.FileName;
                }
            }

            ApplyNameBox();

            // A series step with no caption produces a steps.md placeholder nobody fills
            // in later, so ask once here while the screenshot is still on screen.
            if (!saveAs && _save.StepsFile && !string.IsNullOrWhiteSpace(_save.Series)
                && string.IsNullOrWhiteSpace(_save.Caption)) {
                _save.Caption = Prompt.Show(this, "Step caption", "Caption for this step:", "") ?? "";
                if (!string.IsNullOrWhiteSpace(_save.Caption)) _slug = _save.Caption;
            }

            try {
                LastSave = Exporter.Save(_working, _anns.ToArray(), _save, explicitPath,
                                         _slug, _source, null, _style);
                DialogResult = DialogResult.OK;
                Close();
            } catch (Exception ex) {
                MessageBox.Show(this, "Save failed:\n\n" + ex.Message, App.Name,
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            // While the Name box has focus every plain key is text, not a shortcut -
            // otherwise typing "SSMS - Restore DB" fires the Select, Redact and Text
            // tools instead of entering a name. Ctrl+S still saves from anywhere.
            bool typing = _tbName != null && _tbName.Control != null && _tbName.Control.Focused;

            switch (keyData) {
                case Keys.Control | Keys.S: DoSave(false); return true;
                case Keys.Control | Keys.Z: if (typing) break; Undo(); return true;
                case Keys.Control | Keys.C: if (typing) break; CopyToClipboard(); return true;
                case Keys.Delete:           if (typing) break; DeleteSelected(); return true;
                case Keys.Escape:
                    if (typing) { _canvas.Focus(); return true; }
                    if (_selected != null) { _selected = null; Redraw(); } else Close();
                    return true;
                case Keys.V: if (typing) break; SelectTool(Tool.Select); return true;
                case Keys.A: if (typing) break; SelectTool(Tool.Arrow); return true;
                case Keys.B: if (typing) break; SelectTool(Tool.Box); return true;
                case Keys.H: if (typing) break; SelectTool(Tool.Highlight); return true;
                case Keys.N: if (typing) break; SelectTool(Tool.Badge); return true;
                case Keys.T: if (typing) break; SelectTool(Tool.Text); return true;
                case Keys.R: if (typing) break; SelectTool(Tool.Redact); return true;
                case Keys.C: if (typing) break; SelectTool(Tool.Crop); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosed(FormClosedEventArgs e) {
            base.OnFormClosed(e);
            foreach (var s in _undo) if (s.Image != null) s.Image.Dispose();
            _undo.Clear();
            if (_bandStrip != null) _bandStrip.Dispose();
            if (_display != null) _display.Dispose();
            if (_base != null) _base.Dispose();
            if (_working != null) _working.Dispose();
        }
    }

    // ---------------------------------------------------------------------------------

    /// The capture flows, shared by the tray, the hotkeys and the PowerShell entry point.
    public static class Session {

        public enum Mode { Region, Window, Full }

        /// The last rectangle chosen on the overlay, so it can be re-shot without
        /// dragging it out again. A tutorial is the same panel ten times over, and
        /// re-dragging it by hand makes every step a slightly different size.
        public static Rectangle LastRegion = Rectangle.Empty;
        public static string LastRegionLabel = null;
        public static bool HasLastRegion { get { return LastRegion.Width > 0 && LastRegion.Height > 0; } }

        /// Capture, open the editor, save. Returns null if the user cancelled anywhere.
        /// delayMs gives you time to open the menu you are trying to photograph - menus
        /// close the moment the overlay takes focus, so without it they cannot be shot.
        public static SaveResult CaptureAndEdit(Mode mode, SaveOptions save, Style style,
                                                bool skipEditor, int delayMs) {
            if (delayMs > 0) System.Threading.Thread.Sleep(delayMs);
            return CaptureAndEdit(mode, save, style, skipEditor);
        }

        public static SaveResult CaptureAndEdit(Mode mode, SaveOptions save, Style style, bool skipEditor) {
            Rectangle v = Grab.VirtualBounds;
            Rectangle sel;
            string label;

            if (mode == Mode.Full) { sel = v; label = "full"; }
            else if (mode == Mode.Window) {
                POINT p; Native.GetCursorPos(out p);
                IntPtr h = Native.TopLevelWindowAt(p.X, p.Y);
                if (h == IntPtr.Zero) return null;
                sel = Native.FrameRect(h);
                label = "window";
            } else {
                using (var desktop = Grab.Screen(v)) {
                    sel = OverlayForm.Select(desktop, v, out label);
                    if (sel == Rectangle.Empty) return null;
                    LastRegion = sel;
                    LastRegionLabel = label;
                    // Crop from the already-captured desktop: no second grab, so nothing
                    // can change between selecting and capturing.
                    var shot0 = Grab.Region(desktop, v, sel);
                    return Finish(shot0, save, style, label, "region:" + sel.X + "," + sel.Y + "," + sel.Width + "," + sel.Height, skipEditor);
                }
            }

            LastRegion = sel;
            LastRegionLabel = label;
            var shot = Grab.Screen(sel);
            return Finish(shot, save, style, label, mode.ToString().ToLowerInvariant(), skipEditor);
        }

        /// Re-shoots the remembered rectangle. Grabs fresh pixels - the point is that the
        /// screen has changed and the frame has not.
        public static SaveResult RepeatLast(SaveOptions save, Style style, bool skipEditor) {
            if (!HasLastRegion) return null;
            var sel = LastRegion;
            var shot = Grab.Screen(sel);
            return Finish(shot, save, style, LastRegionLabel ?? "region",
                          "repeat:" + sel.X + "," + sel.Y + "," + sel.Width + "," + sel.Height, skipEditor);
        }

        static SaveResult Finish(Bitmap shot, SaveOptions save, Style style,
                                 string label, string source, bool skipEditor) {
            string slug = Exporter.Slug(label, "shot");
            if (skipEditor) {
                try { return Exporter.Save(shot, new Ann[0], save, null, slug, source, null, style); }
                finally { shot.Dispose(); }
            }
            using (var ed = new EditorForm(shot, null, style, save, slug, source)) {
                ed.ShowDialog();
                return ed.LastSave;      // the editor disposes the bitmap it was handed
            }
        }

        public static SaveResult EditFile(string path, SaveOptions save, Style style) {
            Bitmap working;
            using (var src = Image.FromFile(path)) {
                working = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(working)) g.DrawImage(src, 0, 0, src.Width, src.Height);
            }
            // Reopen the sidecar if there is one, so a phase-1 CLI shot stays editable.
            Ann[] anns = new Ann[0];
            string sidecar = path + ".srx.json";
            if (File.Exists(sidecar)) {
                try {
                    using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(sidecar))) {
                        System.Text.Json.JsonElement el;
                        if (doc.RootElement.TryGetProperty("annotations", out el))
                            anns = Renderer.FromJson(el.GetRawText());
                    }
                } catch { }
            }
            using (var ed = new EditorForm(working, anns, style, save,
                                           Path.GetFileNameWithoutExtension(path), "file:" + path)) {
                ed.ShowDialog();
                return ed.LastSave;
            }
        }
    }

    // ---------------------------------------------------------------------------------

    /// Hotkey preferences. Each field is a comma-separated preference list: the first
    /// choice that is not already owned by another app wins.
    public class HotkeyConfig {
        public string Region { get; set; }
        public string Window { get; set; }
        public string Full { get; set; }
        public string Repeat { get; set; }

        /// PrintScreen first because it is what everyone reaches for, F9 behind it
        /// because a capture tool that is already installed usually owns PrintScreen.
        public static HotkeyConfig Defaults() {
            return new HotkeyConfig {
                Region = "PrintScreen, F9",
                Window = "Shift+PrintScreen, Shift+F9",
                Full   = "Ctrl+PrintScreen, Ctrl+F9",
                Repeat = "Alt+PrintScreen, Alt+F9"
            };
        }
    }

    /// One capture profile, fully resolved. The tray holds them all so the profile can be
    /// switched from the menu instead of by restarting with -Profile.
    public class ProfileEntry {
        public string Name { get; set; }
        public SaveOptions Save { get; set; }
        public Style Style { get; set; }

        public string Describe() {
            var bits = new List<string>();
            if (Save != null) {
                if (Save.MaxWidth > 0) bits.Add(Save.MaxWidth + "px");
                if (Save.Shadow) bits.Add("shadow");
                if (Save.StepsFile) bits.Add("steps.md");
                if (Save.Clipboard) bits.Add("clipboard");
            }
            if (Style != null && Renderer.BandPos(Style) != null) bits.Add("band");
            return bits.Count > 0 ? Name + "   (" + string.Join(", ", bits) + ")" : Name;
        }
    }

    public class TrayContext : ApplicationContext {
        readonly NotifyIcon _icon;
        readonly HotkeyWindow _hotkeys;
        readonly ProfileEntry[] _profiles;
        int _activeIndex;
        string _series;
        readonly Dictionary<int, string> _hotkeyLabels = new Dictionary<int, string>();
        ToolStripMenuItem _miRegion, _miWindow, _miFull, _miRepeat, _miProfile, _miSeries;
        string _lastPath;

        const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_WIN = 0x0008;
        const int HK_REGION = 1, HK_WINDOW = 2, HK_FULL = 3, HK_REPEAT = 4;

        /// Parses "Ctrl+Shift+F9" / "PrintScreen" / "F9" into RegisterHotKey arguments.
        /// Returns false if the text cannot be understood.
        public static bool ParseHotkey(string text, out uint modifiers, out uint vk, out string pretty) {
            modifiers = 0; vk = 0; pretty = text;
            if (string.IsNullOrWhiteSpace(text)) return false;

            var parts = text.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            var names = new List<string>();
            string keyPart = null;

            foreach (var raw in parts) {
                string p = raw.Trim();
                switch (p.ToLowerInvariant()) {
                    case "ctrl": case "control": modifiers |= MOD_CONTROL; names.Add("Ctrl"); break;
                    case "shift":                modifiers |= MOD_SHIFT;   names.Add("Shift"); break;
                    case "alt":                  modifiers |= MOD_ALT;     names.Add("Alt"); break;
                    case "win": case "windows":  modifiers |= MOD_WIN;     names.Add("Win"); break;
                    default: keyPart = p; break;
                }
            }
            if (keyPart == null) return false;

            switch (keyPart.ToLowerInvariant()) {
                case "printscreen": case "prtscn": case "prtsc": case "snapshot":
                    vk = 0x2C; names.Add("PrintScreen"); break;
                case "insert": vk = 0x2D; names.Add("Insert"); break;
                case "pause":  vk = 0x13; names.Add("Pause"); break;
                default:
                    Keys parsed;
                    if (!Enum.TryParse(keyPart, true, out parsed)) return false;
                    vk = (uint)parsed;
                    names.Add(parsed.ToString());
                    break;
            }
            pretty = string.Join("+", names);
            return true;
        }

        /// Tries each candidate in order and registers the first one that is free, so a
        /// preferred-but-taken key (PrintScreen) falls back rather than leaving the action
        /// unbound. Returns the label of whatever got bound, or null.
        string Bind(int id, string candidates, string[] fallback, List<string> bound, List<string> failed) {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(candidates))
                list.AddRange(candidates.Split(',').Select(c => c.Trim()).Where(c => c.Length > 0));
            if (list.Count == 0) list.AddRange(fallback);

            string firstChoice = null;
            foreach (var cand in list) {
                uint mods, vk; string pretty;
                if (!ParseHotkey(cand, out mods, out vk, out pretty)) continue;
                if (firstChoice == null) firstChoice = pretty;
                if (_hotkeys.Register(id, mods, vk)) { bound.Add(pretty); return pretty; }
            }
            if (firstChoice != null) failed.Add(firstChoice);
            return null;
        }

        void RelabelMenu() {
            _miRegion.Text = "Capture region…" + Hint(HK_REGION);
            _miWindow.Text = "Capture window under cursor" + Hint(HK_WINDOW);
            _miFull.Text   = "Capture full screen" + Hint(HK_FULL);
            _miRepeat.Text = "Repeat last region" + Hint(HK_REPEAT);
            _miRepeat.Enabled = Session.HasLastRegion;

            _miProfile.Text = "Profile: " + Active.Name;
            foreach (ToolStripMenuItem it in _miProfile.DropDownItems)
                it.Checked = string.Equals((string)it.Tag, Active.Name, StringComparison.OrdinalIgnoreCase);

            _miSeries.Text = string.IsNullOrWhiteSpace(_series)
                ? "Series: (none)…"
                : "Series: " + _series + "…";
        }

        string Hint(int id) {
            string k;
            return _hotkeyLabels.TryGetValue(id, out k) && k != null ? "\t" + k : "";
        }

        public ProfileEntry Active { get { return _profiles[_activeIndex]; } }

        /// The active profile's SaveOptions with the current series folded in. Built per
        /// capture so switching profile or series mid-session takes effect immediately.
        SaveOptions CurrentSave() {
            var src = Active.Save;
            var o = new SaveOptions {
                OutputDir = src.OutputDir, FileNameFormat = src.FileNameFormat,
                MaxWidth = src.MaxWidth, Shadow = src.Shadow, Corner = src.Corner,
                Clipboard = src.Clipboard, StepsFile = src.StepsFile,
                ProfileName = src.ProfileName,
                Series = string.IsNullOrWhiteSpace(_series) ? null : _series,
                Caption = null                    // each capture starts caption-free
            };
            return o;
        }

        public TrayContext(ProfileEntry[] profiles, string activeName, HotkeyConfig keys) {
            if (profiles == null || profiles.Length == 0)
                throw new ArgumentException("At least one profile is required.");
            _profiles = profiles;
            _activeIndex = Math.Max(0, Array.FindIndex(profiles,
                p => string.Equals(p.Name, activeName, StringComparison.OrdinalIgnoreCase)));
            if (keys == null) keys = HotkeyConfig.Defaults();

            var menu = new ContextMenuStrip();
            _miRegion = new ToolStripMenuItem("Capture region…", null, (s, e) => Run(Session.Mode.Region));
            _miWindow = new ToolStripMenuItem("Capture window under cursor", null, (s, e) => Run(Session.Mode.Window));
            _miFull   = new ToolStripMenuItem("Capture full screen", null, (s, e) => Run(Session.Mode.Full));
            _miRepeat = new ToolStripMenuItem("Repeat last region", null, (s, e) => RunRepeat());
            menu.Items.Add(_miRegion);
            menu.Items.Add(_miWindow);
            menu.Items.Add(_miFull);
            menu.Items.Add(_miRepeat);

            // Menus close the instant the overlay takes focus, so photographing one
            // needs a head start.
            var timed = new ToolStripMenuItem("Timed capture");
            foreach (int secs in new[] { 3, 5, 10 }) {
                int s2 = secs;
                timed.DropDownItems.Add(new ToolStripMenuItem("Region after " + s2 + " s", null,
                    (s, e) => Run(Session.Mode.Region, s2 * 1000)));
            }
            foreach (int secs in new[] { 3, 5 }) {
                int s2 = secs;
                timed.DropDownItems.Add(new ToolStripMenuItem("Window under cursor after " + s2 + " s", null,
                    (s, e) => Run(Session.Mode.Window, s2 * 1000)));
            }
            menu.Items.Add(timed);
            menu.Items.Add(new ToolStripSeparator());

            // Switching profile used to mean exiting and relaunching with -Profile.
            _miProfile = new ToolStripMenuItem("Profile");
            for (int i = 0; i < _profiles.Length; i++) {
                int idx = i;
                var it = new ToolStripMenuItem(_profiles[i].Describe(), null,
                    (s, e) => { _activeIndex = idx; RelabelMenu(); Balloon(App.Name, "Profile: " + Active.Name); });
                it.Tag = _profiles[i].Name;
                _miProfile.DropDownItems.Add(it);
            }
            _miSeries = new ToolStripMenuItem("Series: (none)…", null, (s, e) => SetSeries());
            menu.Items.Add(_miProfile);
            menu.Items.Add(_miSeries);
            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add("Edit an existing image…", null, (s, e) => EditExisting());
            menu.Items.Add("Open output folder", null, (s, e) => OpenFolder());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitThread());

            _icon = new NotifyIcon {
                Icon = MakeIcon(),
                Text = App.Name,
                Visible = true,
                ContextMenuStrip = menu
            };
            _icon.DoubleClick += (s, e) => Run(Session.Mode.Region);
            // A balloon that names a path but does nothing when clicked is a tease.
            _icon.BalloonTipClicked += (s, e) => RevealLast();

            _hotkeys = new HotkeyWindow();
            _hotkeys.Pressed += id => {
                if (id == HK_REGION) Run(Session.Mode.Region);
                else if (id == HK_WINDOW) Run(Session.Mode.Window);
                else if (id == HK_FULL) Run(Session.Mode.Full);
                else if (id == HK_REPEAT) RunRepeat();
            };

            // Each entry is a preference list: the first choice that is not already owned
            // by another app wins. PrintScreen is worth asking for and usually refused -
            // Greenshot and friends take it - so a plain F-key is the realistic default.
            var bound = new List<string>();
            var failed = new List<string>();
            _hotkeyLabels[HK_REGION] = Bind(HK_REGION, keys.Region, new[] { "PrintScreen", "F9" }, bound, failed);
            _hotkeyLabels[HK_WINDOW] = Bind(HK_WINDOW, keys.Window, new[] { "Shift+PrintScreen", "Shift+F9" }, bound, failed);
            _hotkeyLabels[HK_FULL]   = Bind(HK_FULL,   keys.Full,   new[] { "Ctrl+PrintScreen", "Ctrl+F9" }, bound, failed);
            _hotkeyLabels[HK_REPEAT] = Bind(HK_REPEAT, keys.Repeat, new[] { "Alt+PrintScreen", "Alt+F9" }, bound, failed);
            RelabelMenu();

            Balloon(App.Name + " is running",
                (bound.Count > 0 ? string.Join("  ·  ", bound) : "No hotkeys available - use the tray menu.") +
                (failed.Count > 0 ? "\nAlready taken: " + string.Join(", ", failed) : ""));
        }

        /// The tray/app mark: a red annotation arrow on a white rounded tile. Drawn rather
        /// than shipped as a file, and scalable so the .ico can carry real 48px and 256px
        /// frames instead of an upscaled 32px one.
        public static Bitmap MakeIconBitmap(int size) {
            float s = size / 32f;
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;

                // 16px is the size the tray actually shows, and it is the constraint:
                // a scaled-down 32px design turns to mush there. Small sizes get a
                // hairline border and almost no inset so the arrow keeps the room.
                bool tiny = size <= 20;
                float stroke = tiny ? 1f : Math.Max(1f, 1.4f * s);
                float inset = tiny ? 0.5f : 1.2f * s;
                float radius = (tiny ? 3f : 6.5f) * (tiny ? 1f : s);

                var tile = new RectangleF(inset, inset, size - inset * 2 - 1, size - inset * 2 - 1);
                using (var path = Renderer.RoundedPath(tile, radius)) {
                    using (var back = new SolidBrush(Color.FromArgb(252, 253, 253, 253)))
                        g.FillPath(back, path);
                    // Outline: without it the white tile vanishes on a light taskbar.
                    using (var edge = new Pen(Color.FromArgb(255, 82, 86, 92), stroke))
                        g.DrawPath(edge, path);
                }

                // A longer, slightly thinner stroke reads as a drawn annotation arrow
                // rather than a mouse cursor, and fills the tile better when small.
                using (var pen = new Pen(Color.FromArgb(255, 21, 128, 61), (tiny ? 3.2f : 3.6f) * s)) {
                    pen.StartCap = LineCap.Round;
                    // Cap dimensions are in pen-widths, so they scale with the pen.
                    pen.CustomEndCap = new AdjustableArrowCap(2.6f, 3.0f, true);
                    g.DrawLine(pen, 25f * s, 25.5f * s, 9.5f * s, 9f * s);
                }
            }
            return bmp;
        }

        public static Icon MakeIcon() {
            using (var bmp = MakeIconBitmap(32)) {
                IntPtr h = bmp.GetHicon();
                return (Icon)Icon.FromHandle(h).Clone();
            }
        }

        void Balloon(string title, string text) {
            try { _icon.BalloonTipTitle = title; _icon.BalloonTipText = text; _icon.ShowBalloonTip(4000); } catch { }
        }

        void SetSeries() {
            string v = Prompt.Show(null, App.Name + " - series",
                "Series name (blank for none). Captures go into a numbered folder with a steps.md:",
                _series ?? "");
            if (v == null) return;                       // cancelled
            _series = string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            RelabelMenu();
            Balloon(App.Name, _series == null ? "Series cleared." : "Series: " + _series);
        }

        void RunRepeat() {
            if (!Session.HasLastRegion) { Balloon(App.Name, "No region captured yet."); return; }
            try {
                var res = Session.RepeatLast(CurrentSave(), Active.Style, false);
                if (res == null) return;
                _lastPath = res.Path;
                Balloon("Saved", res.Path + (res.Clipboard ? "  (copied to clipboard)" : ""));
            } catch (Exception ex) {
                MessageBox.Show("Repeat failed:\n\n" + ex.Message, App.Name,
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void Run(Session.Mode mode) { Run(mode, 0); }

        void Run(Session.Mode mode, int delayMs) {
            try {
                if (delayMs > 0) Balloon(App.Name, "Capturing in " + (delayMs / 1000) + " seconds - open your menu now.");
                var res = Session.CaptureAndEdit(mode, CurrentSave(), Active.Style, false, delayMs);
                RelabelMenu();                           // "Repeat last region" may just have become available
                if (res == null) return;
                _lastPath = res.Path;
                Balloon("Saved", res.Path + (res.Clipboard ? "  (copied to clipboard)" : ""));
            } catch (Exception ex) {
                MessageBox.Show("Capture failed:\n\n" + ex.Message, App.Name,
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void EditExisting() {
            using (var d = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp|All files|*.*",
                                                InitialDirectory = Active.Save.OutputDir }) {
                if (d.ShowDialog() != DialogResult.OK) return;
                var res = Session.EditFile(d.FileName, CurrentSave(), Active.Style);
                if (res != null) { _lastPath = res.Path; Balloon("Saved", res.Path); }
            }
        }

        /// Opens Explorer with the last saved file selected, not just its folder.
        void RevealLast() {
            try {
                if (_lastPath != null && File.Exists(_lastPath))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        "explorer.exe", "/select,\"" + _lastPath + "\"") { UseShellExecute = true });
                else OpenFolder();
            } catch { }
        }

        void OpenFolder() {
            string dir = _lastPath != null ? Path.GetDirectoryName(_lastPath) : Active.Save.OutputDir;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }

        protected override void ExitThreadCore() {
            _icon.Visible = false;
            _icon.Dispose();
            _hotkeys.Dispose();
            base.ExitThreadCore();
        }
    }
}
