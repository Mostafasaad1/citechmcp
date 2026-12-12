using System;
using System.Collections.Generic;
using CitechMcp.Server.GraphicsBuilder;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #17 Phase K: allow-listed modal dismissal logic behind
    /// the watchdog — title allow/deny rules and Cancel-button
    /// selection are pure and unit-tested here; the Win32 click path
    /// itself is exercised live only (no Builder process exists in
    /// the offline suite, so dismissal is a no-op here).
    /// </summary>
    public sealed class ModalDialogWatchdogTests
    {
        [Theory]
        [InlineData("Rectangle Properties", true)]
        [InlineData("Button Properties", true)]
        [InlineData("rectangle properties", true)]
        [InlineData("Rectangle Properties - Line", true)]
        [InlineData("Pack Database", false)]
        [InlineData("Project Pack", false)]
        [InlineData("Compile Project", false)]
        [InlineData("Progress", false)]
        [InlineData("Cancel Operation", false)]
        [InlineData("Rectangle Properties - Compile", false)] // deny fragments always win
        [InlineData("Some Other Dialog", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsAllowListedDialogTitle(string title, bool expected)
        {
            Assert.Equal(expected, ModalDialogWatchdog.IsAllowListedDialogTitle(title));
        }

        [Fact]
        public void FindCancelButtonByText()
        {
            var controls = new List<ModalDialogWatchdog.DialogControlInfo>
            {
                new ModalDialogWatchdog.DialogControlInfo { Hwnd = new IntPtr(10), ClassName = "STATIC", Text = "Line", ControlId = -1 },
                new ModalDialogWatchdog.DialogControlInfo { Hwnd = new IntPtr(11), ClassName = "BUTTON", Text = "OK", ControlId = 1 },
                new ModalDialogWatchdog.DialogControlInfo { Hwnd = new IntPtr(12), ClassName = "BUTTON", Text = "Cancel", ControlId = 2 }
            };

            Assert.Equal(new IntPtr(12), ModalDialogWatchdog.FindCancelButton(controls));
        }

        [Fact]
        public void FindCancelButtonByIdWhenTextDiffers()
        {
            var controls = new List<ModalDialogWatchdog.DialogControlInfo>
            {
                new ModalDialogWatchdog.DialogControlInfo { Hwnd = new IntPtr(20), ClassName = "BUTTON", Text = "&Cancel", ControlId = 2 }
            };

            Assert.Equal(new IntPtr(20), ModalDialogWatchdog.FindCancelButton(controls));
        }

        [Fact]
        public void FindCancelButtonIgnoresNonButtonAndMissing()
        {
            var controls = new List<ModalDialogWatchdog.DialogControlInfo>
            {
                new ModalDialogWatchdog.DialogControlInfo { Hwnd = new IntPtr(30), ClassName = "STATIC", Text = "Cancel", ControlId = 2 },
                new ModalDialogWatchdog.DialogControlInfo { Hwnd = new IntPtr(31), ClassName = "BUTTON", Text = "OK", ControlId = 1 }
            };

            Assert.Null(ModalDialogWatchdog.FindCancelButton(controls));
            Assert.Null(ModalDialogWatchdog.FindCancelButton(null));
            Assert.Null(ModalDialogWatchdog.FindCancelButton(new List<ModalDialogWatchdog.DialogControlInfo>()));
        }

        private static ModalDialogWatchdog.DialogControlInfo Button(string text)
        {
            return new ModalDialogWatchdog.DialogControlInfo
            {
                Hwnd = new IntPtr(42),
                ClassName = "BUTTON",
                Text = text,
                ControlId = 1
            };
        }

        [Fact]
        public void IsBlockingCompilerDialog_ProgressWindowWithOnlyCancel_IsNotBlocking()
        {
            var controls = new List<ModalDialogWatchdog.DialogControlInfo>
            {
                Button("Cancel")
            };

            Assert.False(ModalDialogWatchdog.IsBlockingCompilerDialog("#32770", "Compiling...", controls));
        }

        [Theory]
        [InlineData("OK")]
        [InlineData("Yes")]
        [InlineData("No")]
        public void IsBlockingCompilerDialog_ErrorDialogWithConfirmationButton_IsBlocking(string buttonText)
        {
            var controls = new List<ModalDialogWatchdog.DialogControlInfo>
            {
                Button(buttonText)
            };

            Assert.True(ModalDialogWatchdog.IsBlockingCompilerDialog("#32770", "Citect Compiler", controls));
        }

        [Fact]
        public void IsBlockingCompilerDialog_ExcludedClass_IsNotBlocking()
        {
            var controls = new List<ModalDialogWatchdog.DialogControlInfo>
            {
                Button("OK")
            };

            Assert.False(ModalDialogWatchdog.IsBlockingCompilerDialog("ctDraw", "Citect Compiler", controls));
            Assert.False(ModalDialogWatchdog.IsBlockingCompilerDialog("HwndWrapper[internal]", "Citect Compiler", controls));
        }

        [Fact]
        public void ProbeCompilerModalAndSnapshotWithNoCompilerProcessAreEmpty()
        {
            if (System.Diagnostics.Process.GetProcessesByName(ModalDialogWatchdog.CompilerProcessName).Length > 0)
            {
                return;
            }

            using (var watchdog = new ModalDialogWatchdog())
            {
                Assert.Null(watchdog.ProbeCompilerModalNow());
                Assert.Empty(watchdog.SnapshotVisibleWindows(ModalDialogWatchdog.CompilerProcessName));
            }
        }

        [Fact]
        public void TryDismissWithNoBuilderProcessIsNoOp()
        {
            // Never click anything in a live user Builder session:
            // the no-op assertion is only valid with no Builder running.
            if (System.Diagnostics.Process.GetProcessesByName("CtDraw32").Length > 0)
            {
                return;
            }

            using (var watchdog = new ModalDialogWatchdog())
            {
                Assert.False(watchdog.TryDismissAllowListedDialogs());
            }
        }
    }
}
