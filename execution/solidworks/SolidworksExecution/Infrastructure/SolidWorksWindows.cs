using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace SolidworksExecution.Infrastructure
{
    /// <summary>
    /// Sees and answers SolidWorks dialogs through plain Win32, never COM: while a modal dialog is open the
    /// COM call that raised it (and with it the STA thread) is blocked, so this has to work from any thread.
    /// </summary>
    public static class SolidWorksWindows
    {
        private delegate bool EnumProc(IntPtr hwnd, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, StringBuilder l, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private const uint GW_OWNER = 4, WM_GETTEXT = 0x000D, WM_COMMAND = 0x0111, BM_CLICK = 0x00F5, SMTO_ABORTIFHUNG = 2;

        public sealed class Dialog
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public List<string> Text { get; set; }
            public List<string> Buttons { get; set; }
            internal IntPtr Handle;
        }

        private static string ClassOf(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, s.Capacity); return s.ToString(); }

        private static string TitleOf(IntPtr h) { var s = new StringBuilder(512); GetWindowText(h, s, s.Capacity); return s.ToString(); }

        // GetWindowText doesn't read another process's controls; WM_GETTEXT does. Bounded, in case it hangs.
        private static string ControlText(IntPtr h)
        {
            var s = new StringBuilder(2048);
            IntPtr r;
            SendMessageTimeout(h, WM_GETTEXT, (IntPtr)s.Capacity, s, SMTO_ABORTIFHUNG, 200, out r);
            return s.ToString().Trim();
        }

        private static List<IntPtr> Children(IntPtr h)
        {
            var list = new List<IntPtr>();
            EnumChildWindows(h, (c, l) => { if (IsWindowVisible(c)) list.Add(c); return true; }, IntPtr.Zero);
            return list;
        }

        private static List<IntPtr> TopLevel(out HashSet<uint> pids)
        {
            var ids = new HashSet<uint>(Process.GetProcessesByName("SLDWORKS").Select(p => (uint)p.Id));
            pids = ids;
            var list = new List<IntPtr>();
            if (ids.Count > 0)
                EnumWindows((h, l) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (ids.Contains(pid) && IsWindowVisible(h)) list.Add(h);
                    return true;
                }, IntPtr.Zero);
            return list;
        }

        /// <summary>Dialogs waiting for an answer: an enabled window whose owner is disabled, or a standard
        /// message box with no owner (shown during startup).</summary>
        public static List<Dialog> OpenDialogs()
        {
            HashSet<uint> pids;
            var found = new List<Dialog>();
            foreach (var h in TopLevel(out pids))
            {
                var owner = GetWindow(h, GW_OWNER);
                bool modal = owner != IntPtr.Zero ? !IsWindowEnabled(owner) : ClassOf(h) == "#32770";
                if (!modal || !IsWindowEnabled(h)) continue;
                var kids = Children(h);
                if (kids.Any(c => ClassOf(c) == "msctls_progress32")) continue; // working, not asking
                found.Add(new Dialog
                {
                    Handle = h,
                    Id = h.ToInt64().ToString(),
                    Title = TitleOf(h),
                    Text = kids.Where(c => ClassOf(c) == "Static").Select(ControlText).Where(t => t != "").ToList(),
                    Buttons = kids.Where(c => ClassOf(c) == "Button").Select(c => Label(ControlText(c))).Where(t => t != "").ToList()
                });
            }
            return found;
        }

        private static string Label(string s) { return s.Replace("&", "").Trim(); }

        /// <summary>Press the named button. Returns an error message, or null on success.</summary>
        public static string Press(string dialogId, string button)
        {
            var dialogs = OpenDialogs();
            var dialog = string.IsNullOrEmpty(dialogId)
                ? (dialogs.Count == 1 ? dialogs[0] : null)
                : dialogs.FirstOrDefault(d => d.Id == dialogId);
            if (dialog == null)
                return dialogs.Count == 0 ? "No SolidWorks dialog is open." : "Several dialogs are open, or that one has closed. Pass a current dialog id.";
            var target = Children(dialog.Handle).FirstOrDefault(c => ClassOf(c) == "Button"
                && string.Equals(Label(ControlText(c)), Label(button ?? ""), StringComparison.OrdinalIgnoreCase));
            if (target == IntPtr.Zero)
                return $"No button '{button}'. Buttons: {string.Join(", ", dialog.Buttons)}";
            SetForegroundWindow(dialog.Handle);
            PostMessage(target, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            if (Closed(dialog.Handle)) return null;
            // BM_CLICK can be ignored by a dialog that isn't active; send what the click would have sent.
            int id = GetDlgCtrlID(target);
            if (id != 0) PostMessage(GetParent(target), WM_COMMAND, (IntPtr)(id & 0xFFFF), target);
            return Closed(dialog.Handle) ? null : "The button was pressed but the dialog is still open.";
        }

        private static bool Closed(IntPtr h)
        {
            for (int i = 0; i < 15; i++)
            {
                if (!IsWindowVisible(h)) return true;
                System.Threading.Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>PNG (base64) of the open dialog, or of the SolidWorks window when there is none; null if not running.</summary>
        public static string CaptureBase64()
        {
            var dialog = OpenDialogs().FirstOrDefault();
            HashSet<uint> pids;
            var all = TopLevel(out pids);
            IntPtr h = dialog != null ? dialog.Handle : all.Where(w => GetWindow(w, GW_OWNER) == IntPtr.Zero).OrderByDescending(Area).FirstOrDefault();
            RECT r;
            if (h == IntPtr.Zero || !GetWindowRect(h, out r) || r.Right <= r.Left || r.Bottom <= r.Top) return null;
            using (var bmp = new Bitmap(r.Right - r.Left, r.Bottom - r.Top))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    var dc = g.GetHdc();
                    try { PrintWindow(h, dc, 2 /* PW_RENDERFULLCONTENT */); }
                    finally { g.ReleaseHdc(dc); }
                }
                return ToPngBase64(bmp);
            }
        }

        private static long Area(IntPtr h)
        {
            RECT r;
            return GetWindowRect(h, out r) ? (long)(r.Right - r.Left) * (r.Bottom - r.Top) : 0;
        }

        public static string ToPngBase64(Image source)
        {
            // Cap the width: a 4K window would blow past the MCP result limit for no extra legibility.
            double scale = Math.Min(1.0, 1280.0 / source.Width);
            using (var small = new Bitmap(source, Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale))))
            using (var ms = new MemoryStream())
            {
                small.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }
    }
}
