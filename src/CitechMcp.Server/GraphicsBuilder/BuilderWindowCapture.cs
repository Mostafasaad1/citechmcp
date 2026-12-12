using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Production whole-client-area capture of the Graphics Builder main
    /// window for <c>preview_graphics_page(mode:"full")</c> (ticket #25,
    /// ADR 0015 Lane A): locate the <c>ctDraw</c> window, restore it first
    /// when iconic (the embedded Builder window starts minimized with a
    /// 0x0 client rect — a capture that does not restore first captures
    /// nothing), then <c>PrintWindow</c> with <c>PW_RENDERFULLCONTENT</c>
    /// into a compatible-DC bitmap sized to the live client rect and save
    /// PNG bytes. Returns null on every failure condition (no window,
    /// still iconic after the bounded restore poll, 0-size client,
    /// <c>PrintWindow</c> false under both flags) so the bridge falls
    /// back to the V1 thumbnail lanes — this helper never throws for a
    /// failed lane and never scales or crops (the whole client area,
    /// Builder chrome included, per ADR 0014/0015).
    ///
    /// Window-selection rule (pure, see <see cref="SelectMainWindow"/>):
    /// (1) a <c>ctDraw</c> window owned by the process this bridge
    /// launched/bound wins — that PID was already attach-verified by COM
    /// for the target <b>Project</b>/<b>Graphics Page</b>; (2) otherwise
    /// the first visible <c>ctDraw</c> window whose title contains both
    /// the project and page names (case-insensitive — the live title is
    /// <c>Citect Graphics Builder - [Project - Page]</c>); (3) otherwise
    /// no window (never grab an unrelated Builder session by guesswork).
    /// </summary>
    internal static class BuilderWindowCapture
    {
        /// <summary>Win32 <c>PW_RENDERFULLCONTENT</c>: most faithful rendering (ADR 0015 Lane A).</summary>
        private const uint PwRenderFullContent = 2;

        /// <summary>Win32 <c>PW_CLIENTONLY</c>: fallback when <c>PW_RENDERFULLCONTENT</c> fails.</summary>
        private const uint PwClientOnly = 1;

        /// <summary>Win32 <c>SW_RESTORE</c>.</summary>
        private const int SwRestore = 9;

        private const string MainWindowClass = "ctDraw";

        /// <summary>Bounded wait for an iconic main window to restore (ADR 0015: starts minimized).</summary>
        private static readonly TimeSpan RestoreTimeout = TimeSpan.FromSeconds(5);

        private const int RestorePollIntervalMs = 100;

        /// <summary>One enumerated top-level <c>ctDraw</c> window (pure-selection input).</summary>
        internal struct BuilderWindowCandidate
        {
            public IntPtr Hwnd;
            public int ProcessId;
            public string ClassName;
            public string Title;
            public bool IsVisible;
        }

        /// <summary>
        /// Pure window selection over enumerated candidates (see class
        /// remarks for the rule). Returns <see cref="IntPtr.Zero"/> when
        /// no candidate qualifies. Only exact <c>ctDraw</c> class windows
        /// are considered (e.g. <c>ctDraw.zoom</c> is a child/tool window,
        /// never the main frame).
        /// </summary>
        internal static IntPtr SelectMainWindow(
            IReadOnlyList<BuilderWindowCandidate> candidates,
            string projectName,
            string pageName,
            int preferredProcessId)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return IntPtr.Zero;
            }

            if (preferredProcessId > 0)
            {
                foreach (BuilderWindowCandidate candidate in candidates)
                {
                    if (candidate.Hwnd != IntPtr.Zero
                        && candidate.ProcessId == preferredProcessId
                        && IsMainWindowClass(candidate.ClassName))
                    {
                        return candidate.Hwnd;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(projectName) && !string.IsNullOrWhiteSpace(pageName))
            {
                foreach (BuilderWindowCandidate candidate in candidates)
                {
                    if (candidate.Hwnd == IntPtr.Zero
                        || !candidate.IsVisible
                        || !IsMainWindowClass(candidate.ClassName)
                        || string.IsNullOrEmpty(candidate.Title))
                    {
                        continue;
                    }

                    if (candidate.Title.IndexOf(projectName.Trim(), StringComparison.OrdinalIgnoreCase) >= 0
                        && candidate.Title.IndexOf(pageName.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return candidate.Hwnd;
                    }
                }
            }

            return IntPtr.Zero;
        }

        private static bool IsMainWindowClass(string className)
        {
            return string.Equals(className, MainWindowClass, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Captures the bound Builder's main window as PNG bytes at its
        /// actual client-rect size, or null when no usable window exists.
        /// Runs on the bridge STA thread (called via the injected
        /// full-window capture delegate).
        /// </summary>
        internal static byte[] CaptureFullWindowPng(string projectName, string pageName, int preferredProcessId)
        {
            try
            {
                IntPtr hwnd = SelectMainWindow(EnumerateMainWindows(), projectName, pageName, preferredProcessId);
                if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                {
                    return null;
                }

                int width;
                int height;
                if (NativeMethods.IsIconic(hwnd))
                {
                    if (!RestoreWindow(hwnd, out width, out height))
                    {
                        return null;
                    }
                }
                else if (!TryGetClientSize(hwnd, out width, out height))
                {
                    return null;
                }

                return PrintWindowToPng(hwnd, width, height);
            }
            catch (Exception)
            {
                // Any Win32/GDI failure is a failed full lane, never an
                // error: the bridge falls back to the thumbnail lanes.
                return null;
            }
        }

        /// <summary>
        /// <c>SW_RESTORE</c> + bounded poll until the window is no longer
        /// iconic with a positive client rect (~5s, 100ms polls).
        /// </summary>
        private static bool RestoreWindow(IntPtr hwnd, out int width, out int height)
        {
            width = 0;
            height = 0;
            NativeMethods.ShowWindow(hwnd, SwRestore);
            DateTime deadline = DateTime.UtcNow.Add(RestoreTimeout);
            while (DateTime.UtcNow < deadline)
            {
                if (!NativeMethods.IsWindow(hwnd))
                {
                    return false;
                }

                if (!NativeMethods.IsIconic(hwnd) && TryGetClientSize(hwnd, out width, out height))
                {
                    return true;
                }

                Thread.Sleep(RestorePollIntervalMs);
            }

            return false;
        }

        private static bool TryGetClientSize(IntPtr hwnd, out int width, out int height)
        {
            width = 0;
            height = 0;
            var rect = new NativeMethods.Rect();
            if (!NativeMethods.GetClientRect(hwnd, out rect))
            {
                return false;
            }

            width = rect.Right - rect.Left;
            height = rect.Bottom - rect.Top;
            return width > 0 && height > 0;
        }

        /// <summary>
        /// <c>PrintWindow(PW_RENDERFULLCONTENT)</c> into a bitmap-backed
        /// compatible DC at the client-rect size, retrying once with
        /// <c>PW_CLIENTONLY</c> when the first call reports failure
        /// (ADR 0015 Lane A; flags=0 partial-paints and is never used).
        /// </summary>
        private static byte[] PrintWindowToPng(IntPtr hwnd, int width, int height)
        {
            using (var bitmap = new Bitmap(width, height))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                IntPtr hdc = graphics.GetHdc();
                bool printed;
                try
                {
                    printed = NativeMethods.PrintWindow(hwnd, hdc, PwRenderFullContent);
                    if (!printed)
                    {
                        printed = NativeMethods.PrintWindow(hwnd, hdc, PwClientOnly);
                    }
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }

                if (!printed)
                {
                    return null;
                }

                using (var stream = new MemoryStream())
                {
                    bitmap.Save(stream, ImageFormat.Png);
                    return stream.ToArray();
                }
            }
        }

        private static List<BuilderWindowCandidate> EnumerateMainWindows()
        {
            var candidates = new List<BuilderWindowCandidate>();
            NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                string className = NativeMethods.ClassName(hwnd);
                if (IsMainWindowClass(className))
                {
                    int pid;
                    NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                    candidates.Add(new BuilderWindowCandidate
                    {
                        Hwnd = hwnd,
                        ProcessId = pid,
                        ClassName = className,
                        Title = NativeMethods.WindowText(hwnd),
                        IsVisible = NativeMethods.IsWindowVisible(hwnd)
                    });
                }

                return true;
            }, IntPtr.Zero);
            return candidates;
        }

        private static class NativeMethods
        {
            public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

            [StructLayout(LayoutKind.Sequential)]
            public struct Rect
            {
                public int Left;
                public int Top;
                public int Right;
                public int Bottom;
            }

            [DllImport("user32.dll")]
            public static extern bool EnumWindows(EnumProc callback, IntPtr lParam);

            [DllImport("user32.dll")]
            public static extern int GetWindowThreadProcessId(IntPtr hwnd, out int processId);

            [DllImport("user32.dll")]
            public static extern bool IsWindowVisible(IntPtr hwnd);

            [DllImport("user32.dll")]
            public static extern bool IsWindow(IntPtr hwnd);

            [DllImport("user32.dll")]
            public static extern bool IsIconic(IntPtr hwnd);

            [DllImport("user32.dll")]
            public static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

            [DllImport("user32.dll")]
            public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int maxCount);

            public static string WindowText(IntPtr hwnd)
            {
                var buffer = new StringBuilder(1024);
                GetWindowText(hwnd, buffer, buffer.Capacity);
                return buffer.ToString();
            }

            public static string ClassName(IntPtr hwnd)
            {
                var buffer = new StringBuilder(256);
                GetClassName(hwnd, buffer, buffer.Capacity);
                return buffer.ToString();
            }
        }
    }
}
