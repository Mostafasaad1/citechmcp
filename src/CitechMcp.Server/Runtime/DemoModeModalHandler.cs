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
        private static readonly TimeSpan CloseVerifyTimeout = TimeSpan.FromSeconds(2);
        private const int CloseVerifyPollMs = 100;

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

                NativeMethods.PostMessage(demo.DemoOkButtonHwnd, BmClick, IntPtr.Zero, IntPtr.Zero);
                if (!WaitForWindowGone(demo.Hwnd))
                {
                    result.FailureReason = "Demo Mode modal on owned pid " + demo.Snapshot.OwnerPid
                        + " did not close after clicking its OK button (control ID 1).";
                    return result;
                }

                result.DemoModeAccepted = true;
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
