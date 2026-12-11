using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using CitechMcp.Core.Seams;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Modal-dialog watchdog for Graphics Builder: a separate polling
    /// path (background thread, Win32 window enumeration — never the
    /// COM STA thread) that watches the windows owned by
    /// <c>CtDraw32.exe</c> processes and reports the first visible
    /// window that looks like a blocking modal dialog, with its title
    /// and child-control text on a best-effort basis.
    ///
    /// Limitations (documented in ADR 0007): CtDraw custom controls do
    /// not always use the standard <c>#32770</c> dialog class, child
    /// text is read with <c>GetWindowText</c> (list-view/grid content
    /// such as compile messages is not reliably readable cross-process),
    /// and the main Builder frame (<c>ctDraw</c>) plus known shell/tool
    /// windows are excluded by class name. Detection is therefore a
    /// fail-fast heuristic, not a guarantee.
    /// </summary>
    public sealed class ModalDialogWatchdog : IDisposable
    {
        public const string BuilderProcessName = "CtDraw32";

        private static readonly HashSet<string> ExcludedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ctDraw", "ctDraw.zoom", "ctRollup", "OleDdeWndClass",
            "IME", "MSCTFIME UI", "CiceroUIWndFrame", "MediaContextNotificationWindow",
            "SystemResourceNotifyWindow", "GDI+ Hook Window Class", "tooltips_class32",
            "SysShadow", "ComboLBox", "DDEML_TRANSITION_WINDOW"
        };

        /// <summary>
        /// Phase K dismiss allow-list: only property-sheet dialogs that
        /// drawing primitives open as a side effect in the embedded
        /// Builder (observed live: "Rectangle Properties"). Dismissal
        /// is Cancel-only and only on the rollback/reload path — never
        /// mid-batch (detection there still fails fast). Title-fragment
        /// match (case-insensitive); deny fragments always win.
        /// </summary>
        private static readonly string[] AllowListedTitleFragments = { "Rectangle Properties", "Button Properties" };

        /// <summary>Dialogs that must NEVER be dismissed by this path (Pack shows a cancel dialog; Compile/Progress are operation UI).</summary>
        private static readonly string[] NeverDismissTitleFragments = { "pack", "compile", "progress", "cancel" };

        private const int IdCancel = 2;
        private const uint BmClick = 0x00F5;

        internal static bool IsAllowListedDialogTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return false;
            }

            foreach (string deny in NeverDismissTitleFragments)
            {
                if (title.IndexOf(deny, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }

            foreach (string allow in AllowListedTitleFragments)
            {
                if (title.IndexOf(allow, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        internal struct DialogControlInfo
        {
            public IntPtr Hwnd;
            public string ClassName;
            public string Text;
            public int ControlId;
        }

        /// <summary>First Button control whose text is "Cancel" or whose dialog control ID is IDCANCEL (2); null when none.</summary>
        internal static IntPtr? FindCancelButton(IReadOnlyList<DialogControlInfo> controls)
        {
            if (controls == null)
            {
                return null;
            }

            foreach (DialogControlInfo control in controls)
            {
                if (!string.Equals(control.ClassName, "BUTTON", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (control.ControlId == IdCancel
                    || string.Equals(control.Text?.Trim(), "Cancel", StringComparison.OrdinalIgnoreCase))
                {
                    return control.Hwnd;
                }
            }

            return null;
        }

        /// <summary>
        /// Best-effort dismissal of allow-listed dialogs currently open
        /// on Builder processes: BM_CLICKs their Cancel button (bounded
        /// retries) and verifies the dialog window is gone. Returns
        /// true when a dialog was dismissed. Never touches
        /// non-allow-listed dialogs. Used on the rollback/reload path
        /// only (`ReloadGraphicsPage`); mid-batch detection semantics
        /// are unchanged.
        /// </summary>
        public bool TryDismissAllowListedDialogs()
        {
            HashSet<int> pids = BuilderProcessIds();
            if (pids.Count == 0)
            {
                return false;
            }

            bool dismissedAny = false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                IntPtr dialog = FindAllowListedDialog(pids);
                if (dialog == IntPtr.Zero)
                {
                    break;
                }

                IntPtr? cancel = FindCancelButton(CollectControls(dialog));
                if (cancel == null)
                {
                    break;
                }

                NativeMethods.PostMessage(cancel.Value, BmClick, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(500);
                if (!NativeMethods.IsWindow(dialog))
                {
                    dismissedAny = true;
                    break;
                }
            }

            return dismissedAny;
        }

        private static IntPtr FindAllowListedDialog(HashSet<int> pids)
        {
            IntPtr found = IntPtr.Zero;
            EnumTopWindows(pids, delegate(IntPtr hwnd, string cls, string title)
            {
                if (found == IntPtr.Zero && IsAllowListedDialogTitle(title))
                {
                    found = hwnd;
                }
            });
            return found;
        }

        private static List<DialogControlInfo> CollectControls(IntPtr parent)
        {
            var controls = new List<DialogControlInfo>();
            NativeMethods.EnumChildWindows(parent, delegate(IntPtr hwnd, IntPtr lParam)
            {
                controls.Add(new DialogControlInfo
                {
                    Hwnd = hwnd,
                    ClassName = NativeMethods.ClassName(hwnd),
                    Text = NativeMethods.WindowText(hwnd),
                    ControlId = NativeMethods.GetDlgCtrlID(hwnd)
                });
                return true;
            }, IntPtr.Zero);
            return controls;
        }

        private readonly object _gate = new object();
        private Thread _pollThread;
        private volatile bool _stop;
        private volatile ModalDialogInfo _last;

        /// <summary>Last polled dialog, or null when none was detected.</summary>
        public ModalDialogInfo LastDialog
        {
            get { return _last; }
        }

        /// <summary>Start the background polling path if not already running.</summary>
        public void EnsurePolling()
        {
            lock (_gate)
            {
                if (_pollThread != null) return;
                _pollThread = new Thread(PollLoop);
                _pollThread.Name = "CitechMcp Builder modal watchdog";
                _pollThread.IsBackground = true;
                _pollThread.Start();
            }
        }

        /// <summary>Immediate one-shot probe (also refreshes <see cref="LastDialog"/>).</summary>
        public ModalDialogInfo ProbeNow()
        {
            ModalDialogInfo found = Detect();
            _last = found;
            return found;
        }

        /// <summary>
        /// Best-effort text of a visible compile-messages style window
        /// owned by a Builder process (title contains "Compile"), read
        /// from its child controls. Empty string when none is present.
        /// Used as a secondary raw-compile-text source; see ADR 0007.
        /// </summary>
        public string ReadCompileWindowText()
        {
            HashSet<int> pids = BuilderProcessIds();
            if (pids.Count == 0) return string.Empty;

            string text = string.Empty;
            EnumTopWindows(pids, delegate(IntPtr hwnd, string cls, string title)
            {
                if (!string.IsNullOrEmpty(title) && title.IndexOf("Compile", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    text = CollectChildText(hwnd);
                }
            });
            return text ?? string.Empty;
        }

        public void Dispose()
        {
            _stop = true;
            Thread thread;
            lock (_gate) { thread = _pollThread; }
            if (thread != null) thread.Join(TimeSpan.FromSeconds(1));
        }

        private void PollLoop()
        {
            while (!_stop)
            {
                try { _last = Detect(); }
                catch { _last = null; }
                Thread.Sleep(500);
            }
        }

        private static ModalDialogInfo Detect()
        {
            HashSet<int> pids = BuilderProcessIds();
            if (pids.Count == 0) return null;

            ModalDialogInfo found = null;
            EnumTopWindows(pids, delegate(IntPtr hwnd, string cls, string title)
            {
                if (found != null) return;
                if (ExcludedClasses.Contains(cls)) return;
                if (cls.StartsWith("HwndWrapper", StringComparison.OrdinalIgnoreCase)) return;
                bool isDialogClass = string.Equals(cls, "#32770", StringComparison.Ordinal);
                if (isDialogClass || !string.IsNullOrEmpty(title))
                {
                    string childText = CollectChildText(hwnd);
                    found = new ModalDialogInfo
                    {
                        Title = title ?? string.Empty,
                        Text = childText
                    };
                }
            });
            return found;
        }

        private static HashSet<int> BuilderProcessIds()
        {
            var ids = new HashSet<int>();
            foreach (Process process in Process.GetProcessesByName(BuilderProcessName))
            {
                try { ids.Add(process.Id); }
                finally { process.Dispose(); }
            }

            return ids;
        }

        private static void EnumTopWindows(HashSet<int> pids, Action<IntPtr, string, string> visit)
        {
            NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (!NativeMethods.IsWindowVisible(hwnd)) return true;
                int pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (!pids.Contains(pid)) return true;
                visit(hwnd, NativeMethods.ClassName(hwnd), NativeMethods.WindowText(hwnd));
                return true;
            }, IntPtr.Zero);
        }

        private static string CollectChildText(IntPtr parent)
        {
            var parts = new List<string>();
            NativeMethods.EnumChildWindows(parent, delegate(IntPtr hwnd, IntPtr lParam)
            {
                string cls = NativeMethods.ClassName(hwnd);
                string text = NativeMethods.WindowText(hwnd);
                if (!string.IsNullOrEmpty(text)
                    && (string.Equals(cls, "STATIC", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cls, "BUTTON", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cls, "EDIT", StringComparison.OrdinalIgnoreCase)))
                {
                    parts.Add(text.Trim());
                }

                return true;
            }, IntPtr.Zero);
            return string.Join("; ", parts.ToArray());
        }

        private static class NativeMethods
        {
            public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

            [DllImport("user32.dll")]
            public static extern bool EnumWindows(EnumProc callback, IntPtr lParam);

            [DllImport("user32.dll")]
            public static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr lParam);

            [DllImport("user32.dll")]
            public static extern int GetWindowThreadProcessId(IntPtr hwnd, out int processId);

            [DllImport("user32.dll")]
            public static extern bool IsWindowVisible(IntPtr hwnd);

            [DllImport("user32.dll")]
            public static extern bool IsWindow(IntPtr hwnd);

            [DllImport("user32.dll")]
            public static extern int GetDlgCtrlID(IntPtr hwnd);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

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
