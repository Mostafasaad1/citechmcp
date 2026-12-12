using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using CitechMcp.Core.Seams;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Production <c>PrintWindow</c> capture of the **Runtime** Client
    /// window for <c>runtime_capture_screenshot</c> (ticket #29, ADR
    /// 0016; Builder-lane technique of ADR 0015, generalized here in a
    /// small Runtime-specific helper rather than disturbing the proven
    /// Builder capture): enumerate top-level windows, select the
    /// Runtime Client window (pure rule in <see cref="SelectClientWindow"/>),
    /// restore it first when iconic, then <c>PrintWindow</c> with
    /// <c>PW_RENDERFULLCONTENT</c> (retrying <c>PW_CLIENTONLY</c>) into
    /// a bitmap sized to the live client rect and save PNG bytes.
    /// Returns null on every failure condition (no qualifying window,
    /// still iconic after the bounded restore poll, 0-size client,
    /// <c>PrintWindow</c> false under both flags) so the adapter maps
    /// "no Client window" to <c>validation_failed</c>/
    /// <c>runtime_not_running</c> — this helper never throws for a
    /// failed capture and never touches any target process.
    ///
    /// Window-selection rule (pure, see <see cref="SelectClientWindow"/>):
    /// only windows owned by a <c>Citect32.exe</c> process qualify —
    /// Citect Studio (<c>CitectIDE.exe</c>) and Graphics Builder
    /// (<c>CtDraw32.exe</c>) windows are never captured, whatever their
    /// titles. Among visible, titled <c>Citect32</c> windows: (1) when a
    /// <c>project_name</c> was supplied, the first whose title contains
    /// it (case-insensitive — the spike's live Client title was e.g.
    /// <c>PumpDemo</c>); when none matches, no window qualifies (never
    /// grab another **Project**'s Client window); (2) with no project
    /// filter, the first visible titled <c>Citect32</c> window (the
    /// IO/Alarm/Trend/Report server processes present no visible titled
    /// main window, so a visible titled window is the Client frame).
    /// </summary>
    internal static class RuntimeWindowCapture
    {
        /// <summary>Win32 <c>PW_RENDERFULLCONTENT</c>: most faithful rendering (ADR 0015 Lane A).</summary>
        private const uint PwRenderFullContent = 2;

        /// <summary>Win32 <c>PW_CLIENTONLY</c>: fallback when <c>PW_RENDERFULLCONTENT</c> fails.</summary>
        private const uint PwClientOnly = 1;

        /// <summary>Win32 <c>SW_RESTORE</c>.</summary>
        private const int SwRestore = 9;

        /// <summary>Bounded wait for an iconic Client window to restore.</summary>
        private static readonly TimeSpan RestoreTimeout = TimeSpan.FromSeconds(5);

        private const int RestorePollIntervalMs = 100;

        /// <summary>One enumerated top-level window (pure-selection input).</summary>
        internal struct RuntimeWindowCandidate
        {
            public IntPtr Hwnd;
            public int ProcessId;
            public string ProcessName;
            public string ClassName;
            public string Title;
            public bool IsVisible;
        }

        /// <summary>
        /// Pure Client-window selection over enumerated candidates (see
        /// class remarks). Returns <see cref="IntPtr.Zero"/> when no
        /// candidate qualifies.
        /// </summary>
        internal static IntPtr SelectClientWindow(
            IReadOnlyList<RuntimeWindowCandidate> candidates,
            string projectName)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return IntPtr.Zero;
            }

            bool hasProjectFilter = !string.IsNullOrWhiteSpace(projectName);
            string filter = hasProjectFilter ? projectName.Trim() : null;

            foreach (RuntimeWindowCandidate candidate in candidates)
            {
                if (candidate.Hwnd == IntPtr.Zero
                    || !candidate.IsVisible
                    || !IsCitect32Process(candidate.ProcessName)
                    || string.IsNullOrEmpty(candidate.Title))
                {
                    continue;
                }

                if (hasProjectFilter)
                {
                    if (candidate.Title.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return candidate.Hwnd;
                    }
                }
                else
                {
                    return candidate.Hwnd;
                }
            }

            return IntPtr.Zero;
        }

        private static bool IsCitect32Process(string processName)
        {
            if (string.IsNullOrEmpty(processName))
            {
                return false;
            }

            string name = processName.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - 4);
            }

            return string.Equals(name, "Citect32", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Captures the Runtime Client window matching
        /// <paramref name="projectName"/> (null = no title filter) as a
        /// <see cref="PreviewCapture"/> (<c>capture_source=runtime_window</c>,
        /// PNG bytes at the live client-rect size), or null when no
        /// qualifying window exists / capture fails.
        /// </summary>
        internal static PreviewCapture CaptureRuntimeScreenshot(string projectName)
        {
            try
            {
                IntPtr hwnd = SelectClientWindow(EnumerateWindows(), projectName);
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

                byte[] png = PrintWindowToPng(hwnd, width, height);
                if (png == null)
                {
                    return null;
                }

                return new PreviewCapture
                {
                    ImageBytes = png,
                    CaptureSource = PreviewCaptureSources.RuntimeWindow,
                    MimeType = "image/png",
                    Width = width,
                    Height = height
                };
            }
            catch (Exception)
            {
                // Any Win32/GDI failure is "no usable Client window",
                // never an error out of this lane: the adapter maps it
                // to validation_failed/runtime_not_running.
                return null;
            }
        }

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

        private static List<RuntimeWindowCandidate> EnumerateWindows()
        {
            var candidates = new List<RuntimeWindowCandidate>();
            var processNames = new Dictionary<int, string>();
            NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                int pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                string processName;
                if (!processNames.TryGetValue(pid, out processName))
                {
                    processName = SafeProcessName(pid);
                    processNames[pid] = processName;
                }

                candidates.Add(new RuntimeWindowCandidate
                {
                    Hwnd = hwnd,
                    ProcessId = pid,
                    ProcessName = processName,
                    ClassName = NativeMethods.ClassName(hwnd),
                    Title = NativeMethods.WindowText(hwnd),
                    IsVisible = NativeMethods.IsWindowVisible(hwnd)
                });
                return true;
            }, IntPtr.Zero);
            return candidates;
        }

        private static string SafeProcessName(int pid)
        {
            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    return process.ProcessName;
                }
            }
            catch (Exception)
            {
                // Exited/foreign process: an unknown name never qualifies.
                return null;
            }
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
