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
        public const string CompilerProcessName = "CtCmp32";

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

        /// <summary>Probe-2 locked Yes button control ID on the "Nothing to compile" modal (never No, ID 7).</summary>
        private const int IdYes = 6;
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
        /// First Button control whose normalized text is "Yes" AND
        /// whose dialog control ID is exactly 6 (Probe 2); null when
        /// none. A "Yes" button with any other ID — and always the
        /// "No" button (ID 7) — is never returned.
        /// </summary>
        internal static IntPtr? FindNothingToCompileYesButton(IReadOnlyList<DialogControlInfo> controls)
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

                if (control.ControlId != IdYes)
                {
                    continue;
                }

                string text = (control.Text ?? string.Empty).Replace("&", string.Empty).Trim();
                if (string.Equals(text, "Yes", StringComparison.OrdinalIgnoreCase))
                {
                    return control.Hwnd;
                }
            }

            return null;
        }

        /// <summary>
        /// Strict Probe-2 signature for the force-full fallback modal:
        /// top-level class exactly <c>#32770</c>, title exactly
        /// "Citect Compiler", a child <c>Static</c> containing
        /// "Nothing to compile", and a Yes button with control ID 6.
        /// Pure classification over collected controls (unit-testable
        /// without Win32), mirroring <see cref="IsBlockingCompilerDialog"/>.
        /// </summary>
        internal static bool IsNothingToCompileModal(string className, string title, IReadOnlyList<DialogControlInfo> controls)
        {
            if (!string.Equals(className, "#32770", StringComparison.Ordinal))
            {
                return false;
            }

            if (!string.Equals((title ?? string.Empty).Trim(), "Citect Compiler", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (FindNothingToCompileYesButton(controls) == null || controls == null)
            {
                return false;
            }

            foreach (DialogControlInfo control in controls)
            {
                if (!string.Equals(control.ClassName, "STATIC", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text = control.Text ?? string.Empty;
                if (text.IndexOf("Nothing to compile", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Force-full fallback (Issue #82, Probe 2): clicks ONLY the
        /// verified Yes button (control ID 6) on a CtCmp32-owned
        /// "Nothing to compile" modal matching
        /// <see cref="IsNothingToCompileModal"/>, bounded retries,
        /// verified gone afterwards. Never clicks No (ID 7) and
        /// never touches any other dialog. Returns true when a
        /// matching dialog was dismissed.
        /// </summary>
        public bool TryDismissNothingToCompileDialog()
        {
            HashSet<int> pids = CompilerProcessIds();
            if (pids.Count == 0)
            {
                return false;
            }

            bool dismissedAny = false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                IntPtr dialog = FindNothingToCompileDialog(pids);
                if (dialog == IntPtr.Zero)
                {
                    break;
                }

                IntPtr? yes = FindNothingToCompileYesButton(CollectControls(dialog));
                if (yes == null)
                {
                    break;
                }

                NativeMethods.PostMessage(yes.Value, BmClick, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(250);
                if (!NativeMethods.IsWindow(dialog))
                {
                    dismissedAny = true;
                    break;
                }
            }

            return dismissedAny;
        }

        private static IntPtr FindNothingToCompileDialog(HashSet<int> pids)
        {
            IntPtr found = IntPtr.Zero;
            EnumTopWindows(pids, delegate(IntPtr hwnd, string cls, string title)
            {
                if (found == IntPtr.Zero && IsNothingToCompileModal(cls, title, CollectControls(hwnd)))
                {
                    found = hwnd;
                }
            });
            return found;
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

        private static HashSet<int> ProcessIdsByName(string processName)
        {
            var ids = new HashSet<int>();
            foreach (Process process in Process.GetProcessesByName(processName))
            {
                try { ids.Add(process.Id); }
                finally { process.Dispose(); }
            }

            return ids;
        }

        private static HashSet<int> BuilderProcessIds()
        {
            return ProcessIdsByName(BuilderProcessName);
        }

        private static HashSet<int> CompilerProcessIds()
        {
            return ProcessIdsByName(CompilerProcessName);
        }

        private static readonly string[] BlockingButtonTexts = { "OK", "Yes", "No", "Retry", "Abort", "Ignore" };

        /// <summary>
        /// Classifies a CtCmp32 window as a blocking modal dialog: it must
        /// carry a blocking confirmation button (OK/Yes/No/Retry/Abort/
        /// Ignore), must not be an excluded/HwndWrapper shell class, and
        /// must not be a progress window (title containing Compiling or
        /// Progress — normal non-blocking compile UI, typically only a
        /// Cancel button). Pure classification over collected controls so
        /// it is unit-testable without Win32.
        /// </summary>
        internal static bool IsBlockingCompilerDialog(string className, string title, IReadOnlyList<DialogControlInfo> controls)
        {
            if (className != null
                && (ExcludedClasses.Contains(className)
                    || className.StartsWith("HwndWrapper", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(title)
                && (title.IndexOf("Compiling", StringComparison.OrdinalIgnoreCase) >= 0
                    || title.IndexOf("Progress", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return false;
            }

            if (controls == null)
            {
                return false;
            }

            foreach (DialogControlInfo control in controls)
            {
                if (!string.Equals(control.ClassName, "BUTTON", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text = control.Text != null ? control.Text.Trim() : string.Empty;
                foreach (string blocking in BlockingButtonTexts)
                {
                    if (string.Equals(text, blocking, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// One-shot probe for a blocking modal dialog owned by CtCmp32
        /// (the standalone compiler ProjectCompile dispatches to). Normal
        /// compile/progress windows are not reported (see
        /// <see cref="IsBlockingCompilerDialog"/>).
        /// </summary>
        public ModalDialogInfo ProbeCompilerModalNow()
        {
            HashSet<int> pids = CompilerProcessIds();
            if (pids.Count == 0) return null;

            ModalDialogInfo found = null;
            EnumTopWindows(pids, delegate(IntPtr hwnd, string cls, string title)
            {
                if (found != null) return;
                if (ExcludedClasses.Contains(cls)) return;
                if (cls != null && cls.StartsWith("HwndWrapper", StringComparison.OrdinalIgnoreCase)) return;
                List<DialogControlInfo> controls = CollectControls(hwnd);
                if (IsBlockingCompilerDialog(cls, title, controls))
                {
                    found = new ModalDialogInfo
                    {
                        Title = title ?? string.Empty,
                        Text = CollectChildText(hwnd)
                    };
                }
            });
            return found;
        }

        /// <summary>
        /// Concise snapshot ("ProcessName(pid=N) [Class] 'Title' — child
        /// text") of visible, non-excluded top-level windows owned by any
        /// of the named processes. Used to enrich compiler-wait timeout
        /// diagnostics with live window context.
        /// </summary>
        public IReadOnlyList<string> SnapshotVisibleWindows(params string[] processNames)
        {
            var entries = new List<string>();
            if (processNames == null) return entries;

            foreach (string processName in processNames)
            {
                HashSet<int> pids = ProcessIdsByName(processName);
                if (pids.Count == 0) continue;

                EnumTopWindowsWithPid(pids, delegate(IntPtr hwnd, string cls, string title, int pid)
                {
                    if (cls != null
                        && (ExcludedClasses.Contains(cls)
                            || cls.StartsWith("HwndWrapper", StringComparison.OrdinalIgnoreCase)))
                    {
                        return;
                    }

                    string childText = CollectChildText(hwnd);
                    if (childText != null && childText.Length > 120)
                    {
                        childText = childText.Substring(0, 120) + "...";
                    }

                    entries.Add(processName + "(pid=" + pid + ") [" + (cls ?? string.Empty) + "] '"
                        + (title ?? string.Empty) + "' — " + (childText ?? string.Empty));
                });
            }

            return entries;
        }

        private static void EnumTopWindows(HashSet<int> pids, Action<IntPtr, string, string> visit)
        {
            EnumTopWindowsWithPid(pids, delegate(IntPtr hwnd, string cls, string title, int pid)
            {
                visit(hwnd, cls, title);
            });
        }

        private static void EnumTopWindowsWithPid(HashSet<int> pids, Action<IntPtr, string, string, int> visit)
        {
            NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (!NativeMethods.IsWindowVisible(hwnd)) return true;
                int pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (!pids.Contains(pid)) return true;
                visit(hwnd, NativeMethods.ClassName(hwnd), NativeMethods.WindowText(hwnd), pid);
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
