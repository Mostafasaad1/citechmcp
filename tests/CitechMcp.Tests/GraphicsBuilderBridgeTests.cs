using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Graphics Builder bridge logic through the injectable
    /// <see cref="IComInvoker"/> seam: attach/verify with
    /// <c>builder_project_mismatch</c>, <b>AN</b> enumeration, <b>Genie</b>
    /// schema probing (+cache), compile pass/fail + modal fail-fast,
    /// single-STA-thread marshaling, and timeout → unverified →
    /// re-verify. No real Builder is launched.
    /// </summary>
    public sealed class GraphicsBuilderBridgeTests
    {
        private const int DispEException = unchecked((int)0x80020009);

        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment();
        private readonly FakeComInvoker _invoker = new FakeComInvoker();

        private GraphicsBuilderBridge CreateBridge(Func<ModalDialogInfo> modalProbe = null, TimeSpan? pageTimeout = null)
        {
            return new GraphicsBuilderBridge(
                _host,
                null,
                _invoker,
                new StaComQueue(),
                null,
                modalProbe ?? (delegate { return null; }),
                null,
                pageTimeout,
                null,
                null);
        }

        [Fact]
        public void AttachSucceedsWhenSelectedProjectMatches()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");

                Assert.True(bridge.SessionVerified);
                Assert.True(bridge.VerifyActiveProject("QQ"));
                Assert.False(bridge.VerifyActiveProject("Example"));
            }
        }

        [Fact]
        public void AttachMismatchThrowsBuilderProjectMismatch()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.AttachOrLaunch("qq"));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Contains("Example", ex.Message);
            }
        }

        [Fact]
        public void AttachLaunchesAndSelectsWhenNoInstanceIsRunning()
        {
            _host.GraphicsBuilderRunning = false;
            _invoker.BindThrows = true;
            string selected = null;
            _invoker.On("ProjectSelected", delegate { return new ComInvocationResult(selected, null); });
            _invoker.On("ProjectSelect", delegate(object[] args)
            {
                selected = (string)args[0];
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");

                Assert.True(_invoker.Launched);
                Assert.Equal(1, _invoker.CallCount("ProjectSelect"));
                Assert.True(bridge.SessionVerified);
            }
        }

        [Fact]
        public void AttachDoesNotSelectWhenInstanceWasAlreadyRunning()
        {
            _host.GraphicsBuilderRunning = true;
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");
                Assert.False(_invoker.Launched);
                Assert.Equal(0, _invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void EnumeratePageObjectsReturnsStableAnsAndClasses()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnSequence("PageAllGetFirstAN", FakeComInvoker.Returns(null));
            _invoker.OnSequence("AttributeAN", FakeComInvoker.Returns((short)11), FakeComInvoker.Returns((short)12));
            _invoker.OnSequence("AttributeClass", FakeComInvoker.Returns("Genie"), FakeComInvoker.Returns("Primitive"));
            _invoker.OnSequence("PageAllGetNextAN", FakeComInvoker.Returns(null), FakeComInvoker.Throws(DispEException));

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                IReadOnlyList<GraphicsPageObject> objects = bridge.EnumeratePageObjects("qq", "Home");

                Assert.Equal(2, objects.Count);
                Assert.Equal(11, objects[0].AnimationNumber);
                Assert.Equal("Genie", objects[0].ObjectType);
                Assert.Equal(12, objects[1].AnimationNumber);
                Assert.Equal("Primitive", objects[1].ObjectType);
                Assert.Equal("qq", objects[0].ProjectName);
                Assert.Equal("Home", objects[0].PageName);
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
            }
        }

        [Fact]
        public void EnumeratePageObjectsOpensPageWhenNotActive()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            string active = "Other";
            _invoker.On("PageName", delegate { return new ComInvocationResult(active, null); });
            _invoker.On("PageOpen", delegate(object[] args)
            {
                active = (string)args[1];
                return new ComInvocationResult(null, null);
            });
            _invoker.OnThrows("PageAllGetFirstAN", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                IReadOnlyList<GraphicsPageObject> objects = bridge.EnumeratePageObjects("qq", "Home");

                Assert.Empty(objects);
                Assert.Equal(1, _invoker.CallCount("PageOpen"));
                Assert.True(bridge.VerifyActivePage("qq", "Home"));
            }
        }

        [Fact]
        public void EnumeratePageObjectsOnWrongProjectFailsMismatchWithoutOpening()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.EnumeratePageObjects("qq", "Home"));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
                Assert.Equal(0, _invoker.CallCount("PageAllGetFirstAN"));
            }
        }

        [Fact]
        public void ProbeGenieSchemaReturnsPropertiesAndCaches()
        {
            string directory = CreateTempProjectDir("mylib.ctl");
            try
            {
                _host.Projects["qq"] = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.OnThrows("ProjectFirstInclude", DispEException);
                _invoker.OnSequence("LibraryObjectFirstPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { null, null, null, "Tag", "" }); });
                _invoker.OnSequence("LibraryObjectNextPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { "Privilege", "" }); },
                    FakeComInvoker.Throws(DispEException));

                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    GenieSchema schema = bridge.ProbeGenieSchema("qq", "Motor1");

                    Assert.Equal("Motor1", schema.GenieName);
                    Assert.Equal(new[] { "Tag", "Privilege" }, schema.SubstitutionParameters);

                    GenieSchema second = bridge.ProbeGenieSchema("qq", "Motor1");
                    Assert.Same(schema, second);
                    Assert.Equal(1, _invoker.CallCount("LibraryObjectFirstPropertyEx"));
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void ProbeGenieSchemaNotFoundThrowsNotFound()
        {
            string directory = CreateTempProjectDir("mylib.ctl");
            try
            {
                _host.Projects["qq"] = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.On("LibraryObjectFirstPropertyEx", delegate { throw new ComInvocationException("LibraryObjectFirstPropertyEx", DispEException); });

                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    ToolException ex = Assert.Throws<ToolException>(() => bridge.ProbeGenieSchema("qq", "Missing"));
                    Assert.Equal("not_found", ex.Code.ToWireString());
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void ProjectCompileSuccessReturnsPassedReport()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("ProjectCompile", null);
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                CompileReport report = bridge.ProjectCompile("qq");

                Assert.True(report.Passed);
                Assert.Equal("qq", report.ProjectName);
                Assert.Empty(report.Diagnostics);
            }
        }

        [Fact]
        public void ProjectCompileFailureReturnsRawTextAndDiagnostics()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.On("ProjectCompile", delegate { throw new ComInvocationException("ProjectCompile", DispEException, "ERROR VARIABLE|Tag1\nWARNING PAGES"); });
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                CompileReport report = bridge.ProjectCompile("qq");

                Assert.False(report.Passed);
                Assert.Contains("ERROR VARIABLE", report.RawOutput);
                Assert.Equal(2, report.Diagnostics.Count);
                Assert.Equal("ERROR VARIABLE|Tag1", report.Diagnostics[0].Message);
            }
        }

        [Fact]
        public void ProjectCompileWithModalDialogFailsFastBeforeInvoking()
        {
            var dialog = new ModalDialogInfo { Title = "Citect Graphics Builder", Text = "Save changes?" };
            using (GraphicsBuilderBridge bridge = CreateBridge(modalProbe: delegate { return dialog; }))
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.ProjectCompile("qq"));
                Assert.Equal("builder_modal_dialog", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("ProjectCompile"));
            }
        }

        [Fact]
        public void AllComCallsRunOnOneStaThread()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");
                Assert.True(bridge.VerifyActiveProject("qq"));

                int[] threadIds = _invoker.ThreadIds.ToArray();
                Assert.NotEmpty(threadIds);
                Assert.Single(threadIds.Distinct());
                Assert.NotEqual(Thread.CurrentThread.ManagedThreadId, threadIds[0]);
            }
        }

        [Fact]
        public void StaTimeoutMarksSessionUnverifiedAndNextCallReverifies()
        {
            var release = new ManualResetEventSlim(false);
            _invoker.On("ProjectSelected", delegate
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return new ComInvocationResult("qq", null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(pageTimeout: TimeSpan.FromMilliseconds(250)))
            {
                bool verified = bridge.VerifyActiveProject("qq");
                Assert.False(verified);
                Assert.False(bridge.SessionVerified);

                release.Set();
                // Let the blocked STA item drain, then re-verify must
                // issue a FRESH ProjectSelected read on the STA thread.
                Thread.Sleep(400);
                Assert.True(bridge.VerifyActiveProject("qq"));
                Assert.True(_invoker.CallCount("ProjectSelected") >= 2);
            }
        }

        [Fact]
        public void ReloadGraphicsPageReopensPageInVerifiedProject()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            string active = "Home";
            _invoker.On("PageName", delegate { return new ComInvocationResult(active, null); });
            _invoker.On("PageOpen", delegate(object[] args)
            {
                active = (string)args[1];
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                // Even though Home is already active, reload must re-issue
                // PageOpen so Builder re-reads the restored .ctg from disk.
                bridge.ReloadGraphicsPage("qq", "Home");

                Assert.Equal(1, _invoker.CallCount("PageOpen"));
                Assert.True(bridge.VerifyActivePage("qq", "Home"));
            }
        }

        [Fact]
        public void ReloadGraphicsPageOnWrongProjectFailsMismatchWithoutPageOpen()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.ReloadGraphicsPage("qq", "Home"));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
            }
        }

        [Fact]
        public void MutationAndPreviewAreClearlyNotSupportedYet()
        {
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                Assert.Throws<NotSupportedException>(() => bridge.ApplyMutation("qq", "Home", new GraphicsPageMutation()));
                Assert.Throws<NotSupportedException>(() => bridge.CapturePreview("qq", "Home"));
            }
        }

        [Fact]
        public void CreateGraphicsPageBlankUsesPageNewAndPageSaveAs()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            object[] pageNewArgs = null;
            _invoker.On("PageNew", delegate(object[] args)
            {
                pageNewArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("PageSaveAs", null);
            _invoker.OnReturns("PageName", "NewPage");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.CreateGraphicsPage("qq", "NewPage", null, null, null);

                Assert.Equal(1, _invoker.CallCount("PageNew"));
                Assert.Equal(1, _invoker.CallCount("PageSaveAs"));
                Assert.Equal("qq", pageNewArgs[0]);
                Assert.Equal(string.Empty, pageNewArgs[1]);
                Assert.Equal(string.Empty, pageNewArgs[2]);
                Assert.Equal((short)0, pageNewArgs[3]);
                Assert.Equal(false, pageNewArgs[4]);
                Assert.Equal(false, pageNewArgs[5]);
                Assert.True(bridge.VerifyActivePage("qq", "NewPage"));
            }
        }

        [Fact]
        public void CreateGraphicsPageFromStylePicksBlankTemplateViaLibraryEnumeration()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.On("LibraryFirstObject", delegate
            {
                return new ComInvocationResult(null, new object[] { null, null, null, "normal@XGA" });
            });
            _invoker.OnSequence("LibraryNextObject",
                delegate { return new ComInvocationResult(null, new object[] { "blank@XGA" }); },
                FakeComInvoker.Throws(DispEException));

            object[] pageNewArgs = null;
            _invoker.On("PageNew", delegate(object[] args)
            {
                pageNewArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("PageSaveAs", null);
            _invoker.OnReturns("PageName", "TemplatedPage");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.CreateGraphicsPage("qq", "TemplatedPage", "Include", "standard", null);

                Assert.Equal(1, _invoker.CallCount("LibraryFirstObject"));
                Assert.Equal(1, _invoker.CallCount("PageNew"));
                Assert.Equal("Include", pageNewArgs[0]);
                Assert.Equal("standard", pageNewArgs[1]);
                Assert.Equal("blank@XGA", pageNewArgs[2]);
                Assert.Equal((short)0, pageNewArgs[3]);
                Assert.Equal(true, pageNewArgs[4]);
                Assert.Equal(true, pageNewArgs[5]);
                Assert.Equal(1, _invoker.CallCount("PageSaveAs"));
            }
        }

        [Fact]
        public void CreateGraphicsPageOnWrongProjectFailsMismatchWithoutPageNew()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CreateGraphicsPage("qq", "NewPage", null, null, null));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageNew"));
                Assert.Equal(0, _invoker.CallCount("PageSaveAs"));
            }
        }

        [Fact]
        public void ProbeGenieSchemaWithLibraryReturnsValuesAndSource()
        {
            string directory = CreateTempProjectDir("mylib.ctl");
            try
            {
                _host.Projects["qq"] = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.OnThrows("ProjectFirstInclude", DispEException);
                _invoker.OnSequence("LibraryObjectFirstPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { null, null, null, "Tag", "P1" }); });
                _invoker.OnSequence("LibraryObjectNextPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { "MotorTag", "Pump01" }); },
                    FakeComInvoker.Throws(DispEException));

                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    GenieSchema schema = bridge.ProbeGenieSchema("qq", "Motor1", "mylib");

                    Assert.Equal("mylib", schema.LibraryName);
                    Assert.Equal("qq", schema.SourceProject);
                    Assert.Equal(2, schema.Parameters.Count);
                    Assert.Equal("P1", schema.Parameters[0].DefaultValue);
                    Assert.Equal("Pump01", schema.Parameters[1].DefaultValue);
                    Assert.Equal(new[] { "Tag", "MotorTag" }, schema.SubstitutionParameters);
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        private static string CreateTempProjectDir(params string[] libraryFiles)
        {
            string directory = Path.Combine(Path.GetTempPath(), "citechmcp-bridge-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            foreach (string file in libraryFiles)
            {
                File.WriteAllBytes(Path.Combine(directory, file), new byte[0]);
            }

            return directory;
        }
    }
}
