using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Runtime
{
    /// <summary>
    /// One child control of a candidate Runtime modal dialog, as data
    /// (Issue #82, ADR-0025 Probe 4). No Win32 handles cross this
    /// seam: the production Server handler keeps the button HWND and
    /// only ever clicks a control this snapshot proves is the strict
    /// Demo Mode OK button.
    /// </summary>
    public sealed class DemoModeModalControl
    {
        /// <summary>Win32 window class name (for example <c>Button</c> / <c>Static</c>).</summary>
        public string ClassName { get; set; }

        /// <summary>Child control text as read by the handler.</summary>
        public string Text { get; set; }

        /// <summary>Win32 control ID (<c>GetDlgCtrlID</c>); 65535 (-1 static) for statics.</summary>
        public int ControlId { get; set; }
    }

    /// <summary>
    /// Snapshot of one visible top-level dialog owned by a Runtime
    /// process in the owned session PID set (Issue #82, Probe 4).
    /// Captured class/title/child texts ride failure details honestly
    /// when a modal is not the strict Demo Mode signature.
    /// </summary>
    public sealed class DemoModeModalSnapshot
    {
        /// <summary>Owning process ID of the top-level dialog window.</summary>
        public int OwnerPid { get; set; }

        /// <summary>Top-level window class name.</summary>
        public string ClassName { get; set; }

        /// <summary>Top-level window title.</summary>
        public string Title { get; set; }

        /// <summary>True when the top-level window is visible.</summary>
        public bool IsVisible { get; set; }

        /// <summary>Child controls in enumeration order.</summary>
        public IReadOnlyList<DemoModeModalControl> Controls { get; set; }

        /// <summary>Child Static/Button/Edit texts joined with "; " (captured modal evidence for failure details).</summary>
        public string Text
        {
            get
            {
                if (Controls == null)
                {
                    return string.Empty;
                }

                var parts = new List<string>();
                foreach (DemoModeModalControl control in Controls)
                {
                    if (control == null || string.IsNullOrEmpty(control.Text))
                    {
                        continue;
                    }

                    if (string.Equals(control.ClassName, "Static", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(control.ClassName, "Button", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(control.ClassName, "Edit", StringComparison.OrdinalIgnoreCase))
                    {
                        parts.Add(control.Text.Trim());
                    }
                }

                return string.Join("; ", parts.ToArray());
            }
        }
    }

    /// <summary>
    /// Outcome of one Demo Mode modal inspection pass over the owned
    /// Runtime PIDs: either the strict Demo Mode modal was clicked
    /// and verified gone (<see cref="DemoModeAccepted"/>), or an
    /// unexpected owned modal was captured untouched
    /// (<see cref="UnexpectedModal"/>), or a handling failure occurred
    /// (<see cref="FailureReason"/>). Exactly one of the three shapes
    /// applies per pass; an empty result means "no modal seen yet".
    /// </summary>
    public sealed class DemoModeModalHandlingResult
    {
        /// <summary>True when the strict Demo Mode OK button was clicked and the modal verified gone.</summary>
        public bool DemoModeAccepted { get; set; }

        /// <summary>First non-Demo modal captured on an owned PID (never clicked); null when none was seen.</summary>
        public DemoModeModalSnapshot UnexpectedModal { get; set; }

        /// <summary>Handling failure detail (for example the verified Demo modal did not close after the click).</summary>
        public string FailureReason { get; set; }
    }

    /// <summary>
    /// Injectable seam for the owned-PID Demo Mode modal lane
    /// (Issue #82, ADR-0025 Probe 4): during <c>runtime_start</c>'s
    /// bounded poll the Server adapter hands the handler only the
    /// owned session PID set (launched PID plus baseline-diff child
    /// Runtime PIDs, identity-checked) and only when the caller
    /// passed <c>accept_demo_mode:true</c>. Production implements
    /// this with Win32 enumeration + <c>BM_CLICK</c> in the Server
    /// project; offline tests substitute a scripted fake, so no
    /// Win32 launch ever happens in the unit suite. With
    /// <c>accept_demo_mode:false</c> the handler is never consulted.
    /// </summary>
    public interface IDemoModeModalHandler
    {
        /// <summary>
        /// Inspects visible top-level dialogs owned by
        /// <paramref name="ownedPids"/> only. Clicks strictly the
        /// Probe-4 Demo Mode OK button (see
        /// <see cref="DemoModeModalMatcher"/>) when present and
        /// verifies the modal closes; captures any other owned
        /// <c>#32770</c> modal untouched as unexpected.
        /// </summary>
        DemoModeModalHandlingResult InspectAndHandle(IReadOnlyList<int> ownedPids);
    }

    /// <summary>
    /// Pure strict matcher for the Probe-4-locked Citect Demo Mode
    /// modal signature (ADR-0025): visible top-level class exactly
    /// <c>#32770</c>, title exactly <c>Error</c>, at least one child
    /// <c>Static</c> whose text contains BOTH "No protection key
    /// found" AND "Demo Mode" (case-insensitive, same control), and
    /// a child <c>Button</c> with text <c>OK</c> (mnemonic ampersand
    /// stripped) whose Win32 control ID is exactly <b>1</b>. The
    /// negative control from the spike — title <c>Error</c>, OK
    /// button control ID <b>2</b>, static "Address 0 already used" —
    /// therefore never matches and is never clicked.
    /// </summary>
    public static class DemoModeModalMatcher
    {
        /// <summary>Win32 dialog class of the locked Demo Mode modal.</summary>
        public const string DialogClassName = "#32770";

        /// <summary>Exact title of the locked Demo Mode modal.</summary>
        public const string DialogTitle = "Error";

        /// <summary>Control ID of the Demo Mode OK button (Probe 4 locked; the negative control used 2).</summary>
        public const int DemoOkControlId = 1;

        /// <summary>True when <paramref name="modal"/> matches every Probe-4 condition.</summary>
        public static bool IsDemoModeModal(DemoModeModalSnapshot modal)
        {
            if (modal == null || !modal.IsVisible)
            {
                return false;
            }

            if (!string.Equals(modal.ClassName, DialogClassName, StringComparison.Ordinal))
            {
                return false;
            }

            if (!string.Equals((modal.Title ?? string.Empty).Trim(), DialogTitle, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (FindDemoModeOkButton(modal.Controls) == null)
            {
                return false;
            }

            if (modal.Controls == null)
            {
                return false;
            }

            foreach (DemoModeModalControl control in modal.Controls)
            {
                if (control == null
                    || !string.Equals(control.ClassName, "Static", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text = control.Text ?? string.Empty;
                if (text.IndexOf("No protection key found", StringComparison.OrdinalIgnoreCase) >= 0
                    && text.IndexOf("Demo Mode", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// First Button control with normalized text "OK" and control
        /// ID exactly <see cref="DemoOkControlId"/>; null when none.
        /// An OK-labelled button with any other control ID (the
        /// negative control's ID 2) is never returned.
        /// </summary>
        public static DemoModeModalControl FindDemoModeOkButton(IReadOnlyList<DemoModeModalControl> controls)
        {
            if (controls == null)
            {
                return null;
            }

            foreach (DemoModeModalControl control in controls)
            {
                if (control == null || control.ControlId != DemoOkControlId)
                {
                    continue;
                }

                if (!string.Equals(control.ClassName, "Button", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text = (control.Text ?? string.Empty).Replace("&", string.Empty).Trim();
                if (string.Equals(text, "OK", StringComparison.OrdinalIgnoreCase))
                {
                    return control;
                }
            }

            return null;
        }
    }
}
