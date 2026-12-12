using System;
using System.Collections.Generic;
using CitechMcp.Server.GraphicsBuilder;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #25 window-selection rule for the full-resolution
    /// <c>PrintWindow</c> lane, exercised as a pure function over
    /// synthetic candidates (no Win32 calls, no real Builder window is
    /// enumerated, restored, or captured): (1) the PID this bridge
    /// launched/bound wins; (2) otherwise the first visible
    /// <c>ctDraw</c> window whose title contains both project and page;
    /// (3) otherwise no window (bridge falls back to the thumbnail lanes).
    /// </summary>
    public sealed class BuilderWindowCaptureTests
    {
        private static BuilderWindowCapture.BuilderWindowCandidate Candidate(
            int hwnd, int pid, string className, string title, bool visible)
        {
            return new BuilderWindowCapture.BuilderWindowCandidate
            {
                Hwnd = new IntPtr(hwnd),
                ProcessId = pid,
                ClassName = className,
                Title = title,
                IsVisible = visible
            };
        }

        [Fact]
        public void PrefersBoundPidWindowOverTitleMatch()
        {
            var candidates = new List<BuilderWindowCapture.BuilderWindowCandidate>
            {
                Candidate(2, 999, "ctDraw", "Citect Graphics Builder - [qq - Home]", true),
                Candidate(1, 42, "ctDraw", "Citect Graphics Builder - [qq - Home]", true)
            };

            IntPtr selected = BuilderWindowCapture.SelectMainWindow(candidates, "qq", "Home", 42);

            Assert.Equal(new IntPtr(1), selected);
        }

        [Fact]
        public void BoundPidWindowWinsEvenWhenItsTitleDiffers()
        {
            // The bound PID was already COM-verified for the target
            // Project/Page during attach/open, so its window is
            // authoritative even if the title probe sees something else.
            var candidates = new List<BuilderWindowCapture.BuilderWindowCandidate>
            {
                Candidate(2, 999, "ctDraw", "Citect Graphics Builder - [qq - Home]", true),
                Candidate(1, 42, "ctDraw", "Citect Graphics Builder", true)
            };

            IntPtr selected = BuilderWindowCapture.SelectMainWindow(candidates, "qq", "Home", 42);

            Assert.Equal(new IntPtr(1), selected);
        }

        [Fact]
        public void FallsBackToVisibleTitleMatchWhenBoundPidAbsent()
        {
            var candidates = new List<BuilderWindowCapture.BuilderWindowCandidate>
            {
                // Invisible title match: skipped by the title tier.
                Candidate(1, 100, "ctDraw", "Citect Graphics Builder - [qq - Home]", false),
                // Title contains only the project: skipped.
                Candidate(2, 101, "ctDraw", "Citect Graphics Builder - [qq - Other]", true),
                // Visible title match (case differs): selected.
                Candidate(3, 102, "ctDraw", "Citect Graphics Builder - [QQ - home]", true)
            };

            IntPtr selected = BuilderWindowCapture.SelectMainWindow(candidates, "qq", "Home", 4242);

            Assert.Equal(new IntPtr(3), selected);
        }

        [Fact]
        public void NoQualifyingWindowReturnsZero()
        {
            var candidates = new List<BuilderWindowCapture.BuilderWindowCandidate>();
            var windows = new List<BuilderWindowCapture.BuilderWindowCandidate>
            {
                // Right PID but a tool/child class, never the main frame.
                Candidate(1, 42, "ctDraw.zoom", "Citect Graphics Builder - [qq - Home]", true),
                // Right class/title but invisible, and not the bound PID.
                Candidate(2, 100, "ctDraw", "Citect Graphics Builder - [qq - Home]", false),
                // Right class/visible but the title names another page.
                Candidate(3, 101, "ctDraw", "Citect Graphics Builder - [qq - Other]", true)
            };

            Assert.Equal(IntPtr.Zero, BuilderWindowCapture.SelectMainWindow(windows, "qq", "Home", 42));
            Assert.Equal(IntPtr.Zero, BuilderWindowCapture.SelectMainWindow(candidates, "qq", "Home", 42));
            Assert.Equal(IntPtr.Zero, BuilderWindowCapture.SelectMainWindow(null, "qq", "Home", 42));
        }
    }
}
