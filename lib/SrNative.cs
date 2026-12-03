// SrNative.cs - Win32 interop: DPI, window bounds, hit-testing a window under the cursor,
// and global hotkeys. Compiled together with SrRender.cs / SrUi.cs so all three share it.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ScreenRender {

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    public static class Native {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern IntPtr SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowTextW(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT val, int size);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        static extern int DwmGetWindowAttributeInt(IntPtr h, int attr, IntPtr val, int size);

        delegate bool EnumProc(IntPtr h, IntPtr p);

        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        const int DWMWA_CLOAKED = 14;
        public const uint GA_ROOT = 2;

        /// Per-monitor-v2 if the OS has it, else the legacy system-DPI call. Without this,
        /// captures on a scaled display come back cropped and the coordinates lie.
        public static void MakeDpiAware() {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4)) != IntPtr.Zero) return; } catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        /// The window's real painted bounds, excluding the invisible resize border and
        /// drop shadow that GetWindowRect includes.
        public static RECT FrameBounds(IntPtr h) {
            RECT r;
            if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0
                && r.Right > r.Left && r.Bottom > r.Top) return r;
            GetWindowRect(h, out r);
            return r;
        }

        public static System.Drawing.Rectangle FrameRect(IntPtr h) {
            RECT r = FrameBounds(h);
            return new System.Drawing.Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }

        static bool IsCloaked(IntPtr h) {
            int val = 0;
            IntPtr buf = Marshal.AllocHGlobal(4);
            try { if (DwmGetWindowAttributeInt(h, DWMWA_CLOAKED, buf, 4) == 0) val = Marshal.ReadInt32(buf); }
            catch { } finally { Marshal.FreeHGlobal(buf); }
            return val != 0;
        }

        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
        [DllImport("user32.dll")] static extern IntPtr ChildWindowFromPointEx(IntPtr parent, POINT pt, uint flags);
        [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hWnd, ref POINT pt);

        const uint WM_MOUSEWHEEL = 0x020A;
        const uint MOUSEEVENTF_WHEEL = 0x0800;
        const uint SMTO_ABORTIFHUNG = 0x0002;
        const int WHEEL_DELTA = 120;

        /// Scrolls by posting a wheel message straight at the window. Nothing moves the
        /// physical cursor and nothing else on the desktop is touched - but plenty of
        /// modern apps read raw input and ignore posted wheel messages, so the caller has
        /// to check whether the view actually moved.
        public static void WheelMessage(IntPtr hwnd, int screenX, int screenY, int notches) {
            IntPtr wParam = new IntPtr((notches * WHEEL_DELTA) << 16);
            IntPtr lParam = new IntPtr((screenY << 16) | (screenX & 0xFFFF));
            IntPtr res;
            SendMessageTimeout(hwnd, WM_MOUSEWHEEL, wParam, lParam, SMTO_ABORTIFHUNG, 300, out res);
        }

        /// Scrolls the way a person does: put the pointer over the target, turn the
        /// wheel, put the pointer back. Works everywhere the first method does not,
        /// at the cost of briefly borrowing the mouse.
        public static void WheelAtPoint(int screenX, int screenY, int notches) {
            POINT before;
            GetCursorPos(out before);
            SetCursorPos(screenX, screenY);
            mouse_event(MOUSEEVENTF_WHEEL, 0, 0, notches * WHEEL_DELTA, UIntPtr.Zero);
            SetCursorPos(before.X, before.Y);
        }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after,
            int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);

        const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOMOVE = 0x0002;
        const int SW_RESTORE = 9;

        /// Resizes and optionally moves a window so its VISIBLE frame is the size asked
        /// for. GetWindowRect includes an invisible resize border that the DWM frame
        /// bounds exclude, so setting 1280 naively yields a window that photographs at
        /// about 1264 - every shot in a series subtly the wrong size.
        /// Pass width/height of 0 to leave the size alone; x/y of int.MinValue to leave
        /// the position alone.
        public static bool SetFrameSize(IntPtr hwnd, int width, int height, int x, int y) {
            if (IsIconic(hwnd) || IsZoomed(hwnd)) { ShowWindow(hwnd, SW_RESTORE); System.Threading.Thread.Sleep(150); }

            RECT outer; GetWindowRect(hwnd, out outer);
            RECT frame = FrameBounds(hwnd);
            int padW = (outer.Right - outer.Left) - (frame.Right - frame.Left);
            int padH = (outer.Bottom - outer.Top) - (frame.Bottom - frame.Top);
            int padX = frame.Left - outer.Left;
            int padY = frame.Top - outer.Top;

            uint flags = SWP_NOZORDER | SWP_NOACTIVATE;
            int cx = width > 0 ? width + padW : (outer.Right - outer.Left);
            int cy = height > 0 ? height + padH : (outer.Bottom - outer.Top);

            int nx = outer.Left, ny = outer.Top;
            if (x == int.MinValue || y == int.MinValue) flags |= SWP_NOMOVE;
            else { nx = x - padX; ny = y - padY; }

            return SetWindowPos(hwnd, IntPtr.Zero, nx, ny, cx, cy, flags);
        }

        /// The top-level window under a screen point - what the overlay's window-snap uses.
        public static IntPtr TopLevelWindowAt(int x, int y) {
            var p = new POINT { X = x, Y = y };
            IntPtr h = WindowFromPoint(p);
            if (h == IntPtr.Zero) return IntPtr.Zero;
            IntPtr root = GetAncestor(h, GA_ROOT);
            return root != IntPtr.Zero ? root : h;
        }

        /// "hwnd|title|x|y|w|h" per visible, titled, non-cloaked top-level window.
        /// Cloaked windows are the phantom UWP/virtual-desktop entries that look real and
        /// capture as a black rectangle.
        public static string[] ListWindows() {
            var outp = new List<string>();
            EnumWindows((h, p) => {
                if (!IsWindowVisible(h)) return true;
                int len = GetWindowTextLength(h);
                if (len == 0) return true;
                var sb = new StringBuilder(len + 2);
                GetWindowTextW(h, sb, sb.Capacity);
                string title = sb.ToString();
                if (title.Length == 0) return true;
                if (IsCloaked(h)) return true;
                RECT r = FrameBounds(h);
                int w = r.Right - r.Left, ht = r.Bottom - r.Top;
                if (w <= 1 || ht <= 1) return true;
                outp.Add(string.Format("{0}|{1}|{2}|{3}|{4}|{5}",
                    h.ToInt64(), title.Replace("|", "/"), r.Left, r.Top, w, ht));
                return true;
            }, IntPtr.Zero);
            return outp.ToArray();
        }
    }

    /// A message-only window that turns WM_HOTKEY into a .NET event.
    public class HotkeyWindow : NativeWindow, IDisposable {
        const int WM_HOTKEY = 0x0312;
        readonly List<int> _ids = new List<int>();
        public event Action<int> Pressed;

        public HotkeyWindow() { CreateHandle(new CreateParams()); }

        public bool Register(int id, uint modifiers, uint vk) {
            if (Native.RegisterHotKey(Handle, id, modifiers, vk)) { _ids.Add(id); return true; }
            return false;
        }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_HOTKEY && Pressed != null) Pressed(m.WParam.ToInt32());
            base.WndProc(ref m);
        }

        public void Dispose() {
            foreach (int id in _ids) { try { Native.UnregisterHotKey(Handle, id); } catch { } }
            _ids.Clear();
            DestroyHandle();
        }
    }
}
