using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using CitechMcp.Core.Runtime;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Production <see cref="IDemoModeModalHandler"/> (Issue #82,
    /// ADR-0025 Probe 4): enumerates visible top-level
    /// <c>#32770</c> dialogs owned ONLY by the supplied owned
    /// session PIDs (launched PID + baseline-diff Runtime children
    /// captured by the adapter poll — never foreign PIDs), clicks
    /// <c>BM_CLICK</c> strictly on the verified Demo Mode OK button
    /// (text OK, control ID 1, static "No protection key found" +
    /// "Demo Mode", title "Error" — see
    /// <see cref="DemoModeModalMatcher"/>), verifies the modal
    /// closes, and captures any other owned dialog untouched as
    /// unexpected (the Probe-4 negative control: OK control ID 2,
    /// "Address 0 already used"). The adapter only consults this
    /// handler when the caller passed
    /// <c>accept_demo_mode:true</c>.
    /// </summary>
    internal sealed class Win32DemoModeModalHandler : IDemoModeModalHandler
    {
        private const uint BmClick = 0x00F5;
        private const uint SmtoAbortIfHung = 0x0002;
        // Issue #83 live-gate hardening: a BM_CLICK posted during
        // Client startup can take well over 2s to be pumped (the
        // modal thread is still initializing components). The old
        // 2s verify declared failure immediately and killed an
        // otherwise-healthy start. Verify longer, and treat a slow
        // close as accepted-but-pending: the adapter poll re-calls
        // this handler (sticky accepted) until its own deadline,
        // which remains the honest fail arbiter.
        private static readonly TimeSpan CloseVerifyTimeout = TimeSpan.FromSeconds(10);
        private const int CloseVerifyPollMs = 100;

        private bool _demoModeClickPosted;

        private sealed class DialogCapture
        {
            public IntPtr Hwnd;
            public DemoModeModalSnapshot Snapshot;
            public IntPtr DemoOkButtonHwnd;
        }

        public DemoModeModalHandlingResult InspectAndHandle(IReadOnlyList<int> ownedPids)
        {
            var result = new DemoModeModalHandlingResult();
            if (ownedPids == null || ownedPids.Count == 0)
            {
                return result;
            }

            var owned = new HashSet<int>(ownedPids);
            if (_demoModeClickPosted)
            {
                result.DemoModeAccepted = true;
            }

            // Bounded passes: click a verified Demo modal, then
            // re-enumerate so any remaining owned dialog (a second
            // component's Demo prompt, or the negative-control
            // modal) is decided on fresh evidence.
            for (int pass = 0; pass < 3; pass++)
            {
                List<DialogCapture> dialogs = EnumerateOwnedDialogs(owned);
                if (dialogs.Count == 0)
                {
                    return result;
                }

                DialogCapture demo = null;
                foreach (DialogCapture capture in dialogs)
                {
                    if (DemoModeModalMatcher.IsDemoModeModal(capture.Snapshot)
                        && capture.DemoOkButtonHwnd != IntPtr.Zero)
                    {
                        demo = capture;
                        break;
                    }
                }

                if (demo == null)
                {
                    result.UnexpectedModal = dialogs[0].Snapshot;
                    return result;
                }

                // Issue #83 live evidence: PostMessage BM_CLICK alone
                // was not acted on by the Client component's Demo
                // dialog during this project's startup (modal still
                // present after repeated clicks across the whole
                // 30s start poll), while the same click worked in the
                // ADR-0025 Probe-4/V40 lanes once the dialog was fully
                // established. Send synchronously (bounded) so the
                // click executes inside the dialog's modal loop when
                // it pumps; on timeout fall back to the queued post.
                IntPtr sendResult;
                IntPtr sendReturn = NativeMethods.SendMessageTimeout(
                    demo.DemoOkButtonHwnd, BmClick, IntPtr.Zero, IntPtr.Zero,
                    SmtoAbortIfHung, 5000, out sendResult);
                int sendError = Marshal.GetLastWin32Error();
                bool sent = sendError != 1460 && sendError != 1400;
                if (sendReturn == IntPtr.Zero && !sent)
                {
                    NativeMethods.PostMessage(demo.DemoOkButtonHwnd, BmClick, IntPtr.Zero, IntPtr.Zero);
                }

                _demoModeClickPosted = true;
                result.DemoModeAccepted = true;
                if (!WaitForWindowGone(demo.Hwnd))
                {
                    // Slow close (Issue #83): the click is posted and
                    // accept is sticky; return without FailureReason so
                    // the adapter keeps polling (re-clicking on later
                    // passes if the modal persists) until its deadline.
                    return result;
                }
            }

            return result;
        }

        private static bool WaitForWindowGone(IntPtr hwnd)
        {
            DateTime deadline = DateTime.UtcNow.Add(CloseVerifyTimeout);
            while (DateTime.UtcNow < deadline)
            {
                if (!NativeMethods.IsWindow(hwnd))
                {
                    return true;
                }

                Thread.Sleep(CloseVerifyPollMs);
            }

            return !NativeMethods.IsWindow(hwnd);
        }

        private static List<DialogCapture> EnumerateOwnedDialogs(HashSet<int> ownedPids)
        {
            var dialogs = new List<DialogCapture>();
            NativeMethods.EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (!NativeMethods.IsWindowVisible(hwnd))
                {
                    return true;
                }

                int pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (!ownedPids.Contains(pid))
                {
                    return true;
                }

                string className = NativeMethods.ClassName(hwnd);
                if (!string.Equals(className, DemoModeModalMatcher.DialogClassName, StringComparison.Ordinal))
                {
                    return true;
                }

                var controls = new List<DemoModeModalControl>();
                IntPtr okButton = IntPtr.Zero;
                NativeMethods.EnumChildWindows(hwnd, delegate(IntPtr child, IntPtr childParam)
                {
                    string childClass = NativeMethods.ClassName(child);
                    string childText = NativeMethods.WindowText(child);
                    int controlId = NativeMethods.GetDlgCtrlID(child);
                    controls.Add(new DemoModeModalControl
                    {
                        ClassName = childClass,
                        Text = childText,
                        ControlId = controlId
                    });
                    if (okButton == IntPtr.Zero
                        && string.Equals(childClass, "Button", StringComparison.OrdinalIgnoreCase)
                        && controlId == DemoModeModalMatcher.DemoOkControlId
                        && string.Equals((childText ?? string.Empty).Replace("&", string.Empty).Trim(),
                            "OK", StringComparison.OrdinalIgnoreCase))
                    {
                        okButton = child;
                    }

                    return true;
                }, IntPtr.Zero);

                dialogs.Add(new DialogCapture
                {
                    Hwnd = hwnd,
                    DemoOkButtonHwnd = okButton,
                    Snapshot = new DemoModeModalSnapshot
                    {
                        OwnerPid = pid,
                        ClassName = className,
                        Title = NativeMethods.WindowText(hwnd),
                        IsVisible = true,
                        Controls = controls
                    }
                });
                return true;
            }, IntPtr.Zero);
            return dialogs;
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

            [DllImport("user32.dll", SetLastError = true)]
            public static extern IntPtr SendMessageTimeout(
                IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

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
