using System;
using System.Collections.Generic;
using CitechMcp.Server.Runtime;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #29 Runtime Client window-selection rule, exercised as a
    /// pure function over synthetic candidates (no Win32 enumeration,
    /// no real Runtime/Studio/Builder window is captured, restored, or
    /// disturbed): only visible titled <c>Citect32</c>-owned windows
    /// qualify; a supplied project name must appear in the title (a
    /// wrong-project Client window is never grabbed); Studio
    /// (<c>CitectIDE</c>) and Builder (<c>CtDraw32</c>) windows never
    /// qualify whatever their titles say.
    /// </summary>
    public sealed class RuntimeWindowCaptureTests
    {
        private static RuntimeWindowCapture.RuntimeWindowCandidate Candidate(
            int hwnd, int pid, string processName, string title, bool visible)
        {
            return new RuntimeWindowCapture.RuntimeWindowCandidate
            {
                Hwnd = new IntPtr(hwnd),
                ProcessId = pid,
                ProcessName = processName,
                ClassName = "AfxFrameOrView140s",
                Title = title,
                IsVisible = visible
            };
        }

        [Fact]
        public void ProjectFilterSelectsVisibleClientWindowWithProjectInTitle()
        {
            var candidates = new List<RuntimeWindowCapture.RuntimeWindowCandidate>
            {
                Candidate(1, 100, "Citect32", "OtherProject", true),
                Candidate(2, 101, "Citect32", "PumpDemo - Home", true)
            };

            IntPtr selected = RuntimeWindowCapture.SelectClientWindow(candidates, "PumpDemo");

            Assert.Equal(new IntPtr(2), selected);
        }

        [Fact]
        public void ProjectFilterRejectsWrongProjectWindow()
        {
            var candidates = new List<RuntimeWindowCapture.RuntimeWindowCandidate>
            {
                Candidate(1, 100, "Citect32", "OtherProject - Home", true)
            };

            IntPtr selected = RuntimeWindowCapture.SelectClientWindow(candidates, "PumpDemo");

            Assert.Equal(IntPtr.Zero, selected);
        }

        [Fact]
        public void NoProjectFilterAcceptsFirstVisibleTitledCitect32Window()
        {
            var candidates = new List<RuntimeWindowCapture.RuntimeWindowCandidate>
            {
                // Titleless Citect32 frame (server process): skipped.
                Candidate(1, 100, "Citect32", "", true),
                // Invisible Client window: skipped.
                Candidate(2, 101, "Citect32", "PumpDemo", false),
                Candidate(3, 102, "Citect32", "PumpDemo", true)
            };

            IntPtr selected = RuntimeWindowCapture.SelectClientWindow(candidates, null);

            Assert.Equal(new IntPtr(3), selected);
        }

        [Fact]
        public void StudioAndBuilderWindowsNeverQualifyEvenWithMatchingTitle()
        {
            var candidates = new List<RuntimeWindowCapture.RuntimeWindowCandidate>
            {
                Candidate(1, 200, "CitectIDE", "PumpDemo - Studio", true),
                Candidate(2, 201, "CtDraw32", "Citect Graphics Builder - [PumpDemo - Home]", true),
                Candidate(3, 202, "Citect32", "PumpDemo", true)
            };

            // With a project filter the Client window wins over the
            // (excluded) Studio/Builder title matches...
            Assert.Equal(new IntPtr(3), RuntimeWindowCapture.SelectClientWindow(candidates, "PumpDemo"));
            // ...and without one it is still the only qualifier.
            Assert.Equal(new IntPtr(3), RuntimeWindowCapture.SelectClientWindow(candidates, null));

            var onlyStudioAndBuilder = new List<RuntimeWindowCapture.RuntimeWindowCandidate>
            {
                Candidate(1, 200, "CitectIDE", "PumpDemo", true),
                Candidate(2, 201, "CtDraw32", "PumpDemo", true)
            };

            Assert.Equal(IntPtr.Zero, RuntimeWindowCapture.SelectClientWindow(onlyStudioAndBuilder, null));
            Assert.Equal(IntPtr.Zero, RuntimeWindowCapture.SelectClientWindow(onlyStudioAndBuilder, "PumpDemo"));
        }

        [Fact]
        public void NoQualifyingWindowReturnsZero()
        {
            Assert.Equal(IntPtr.Zero, RuntimeWindowCapture.SelectClientWindow(new List<RuntimeWindowCapture.RuntimeWindowCandidate>(), null));
            Assert.Equal(IntPtr.Zero, RuntimeWindowCapture.SelectClientWindow(null, "PumpDemo"));

            var invisibleOnly = new List<RuntimeWindowCapture.RuntimeWindowCandidate>
            {
                Candidate(1, 100, "Citect32", "PumpDemo", false)
            };

            Assert.Equal(IntPtr.Zero, RuntimeWindowCapture.SelectClientWindow(invisibleOnly, "pumpdemo"));
        }

        [Fact]
        public void ProcessNameMatchingIgnoresExeSuffixAndCase()
        {
            var candidates = new List<RuntimeWindowCapture.RuntimeWindowCandidate>
            {
                Candidate(1, 100, "citect32.exe", "PumpDemo", true)
            };

            Assert.Equal(new IntPtr(1), RuntimeWindowCapture.SelectClientWindow(candidates, "PUMPDEMO"));
        }
    }
}
