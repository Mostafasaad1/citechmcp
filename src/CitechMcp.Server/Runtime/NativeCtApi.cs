using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using CitechMcp.Core.Seams;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Production <see cref="INativeCtApi"/>: loads the real 32-bit
    /// <c>ctapi.dll</c> exactly as ADR 0016 Lane A proved necessary —
    /// resolve Bin from the host-environment seam, then
    /// <c>SetDllDirectory(Bin)</c> → install a Bin-probing
    /// <c>AppDomain.AssemblyResolve</c> handler (the native→managed
    /// satellite <c>Citect.Platform.Transport.Interfaces</c> is probed
    /// from the AppDomain base only) → <c>LoadLibrary(full path)</c> →
    /// <c>GetProcAddress</c> for <c>ctOpen</c>/<c>ctClose</c>/
    /// <c>ctTagRead</c>/<c>ctTagWrite</c>/<c>ctCicode</c> plus (Issue #73)
    /// <c>ctFindFirst</c>/<c>ctFindNext</c>/<c>ctGetProperty</c>/
    /// <c>ctFindClose</c>. A naive
    /// <c>[DllImport("ctapi.dll")]</c> would
    /// hit <c>gle=126</c> and the managed-satellite
    /// <see cref="FileNotFoundException"/> inside <c>ctOpen</c>; both
    /// are mapped here to a load-failure detail + gle instead of ever
    /// propagating. All calls are <c>__stdcall</c> per `ctapi.h`; only
    /// header-declared, spike-proven exports are resolved (the
    /// undocumented exports such as <c>ctIsConnected</c> are never
    /// called — their arity is unknown).
    /// </summary>
    internal sealed class NativeCtApi : INativeCtApi
    {
        private const int InitialBufferChars = 256;
        private const int RetryBufferChars = 1024;

        /// <summary>
        /// <c>ctCicode</c> result-buffer size (ticket #30): generous
        /// (4096 chars) so legitimate result strings are not truncated
        /// into a vendor-side failure (the help states a result longer
        /// than the buffer fails the call even though the function ran).
        /// </summary>
        internal const int CicodeResultBufferChars = 4096;

        /// <summary><c>DBTYPE_STR</c> (`ctapi.h`): the `ctGetProperty` type argument for string reads (Issue #73 spike — every `Alarm` field and every `TRNQUERY` field is read as STR).</summary>
        internal const uint DbTypeStr = 129;

        private const int PropertyBufferChars = 4096;

        private readonly ICitectHostEnvironment _host;
        private readonly object _gate = new object();

        private bool _loaded;
        private string _loadFailureDetail;
        private uint _loadFailureGle;
        private string _binDirectory;
        private bool _assemblyResolveInstalled;

        private CtOpenDelegate _ctOpen;
        private CtCloseDelegate _ctClose;
        private CtTagReadDelegate _ctTagRead;
        private CtTagWriteDelegate _ctTagWrite;
        private CtCicodeDelegate _ctCicode;
        private CtFindFirstDelegate _ctFindFirst;
        private CtFindNextDelegate _ctFindNext;
        private CtGetPropertyDelegate _ctGetProperty;
        private CtFindCloseDelegate _ctFindClose;

        public NativeCtApi(ICitectHostEnvironment host)
        {
            _host = host;
        }

        public bool EnsureLoaded(out string detail, out uint gle)
        {
            lock (_gate)
            {
                if (_loaded)
                {
                    detail = null;
                    gle = 0;
                    return true;
                }

                if (_loadFailureDetail != null)
                {
                    detail = _loadFailureDetail;
                    gle = _loadFailureGle;
                    return false;
                }

                string home = null;
                try
                {
                    home = _host != null ? _host.ResolveCitectHome() : null;
                }
                catch (Exception)
                {
                    home = null;
                }

                string bin = string.IsNullOrWhiteSpace(home)
                    ? null
                    : Path.Combine(home.Trim(), "Bin");
                string dllPath = string.IsNullOrWhiteSpace(bin)
                    ? null
                    : Path.Combine(bin, "ctapi.dll");

                if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                {
                    return FailLocked(out detail, out gle,
                        RuntimeCtApiErrors.ErrorFileNotFound,
                        "CtAPI library not found" + (string.IsNullOrWhiteSpace(dllPath)
                            ? " (no Citect install/Bin directory resolved from the host environment; expected '<CitectHome>\\Bin\\ctapi.dll')."
                            : " at '" + dllPath + "' (expected under the Citect Bin directory resolved from the host environment)."));
                }

                _binDirectory = bin;

                if (!NativeMethods.SetDllDirectory(bin))
                {
                    uint setGle = (uint)Marshal.GetLastWin32Error();
                    return FailLocked(out detail, out gle, setGle,
                        "SetDllDirectory('" + bin + "') failed (gle=" + setGle + ") preparing to load '" + dllPath + "'.");
                }

                InstallAssemblyResolveLocked(bin);

                IntPtr module = NativeMethods.LoadLibrary(dllPath);
                if (module == IntPtr.Zero)
                {
                    uint loadGle = (uint)Marshal.GetLastWin32Error();
                    return FailLocked(out detail, out gle, loadGle,
                        "LoadLibrary('" + dllPath + "') failed (gle=" + loadGle + "): "
                        + new System.ComponentModel.Win32Exception((int)loadGle).Message);
                }

                IntPtr openPtr = NativeMethods.GetProcAddress(module, "ctOpen");
                IntPtr closePtr = NativeMethods.GetProcAddress(module, "ctClose");
                IntPtr readPtr = NativeMethods.GetProcAddress(module, "ctTagRead");
                IntPtr writePtr = NativeMethods.GetProcAddress(module, "ctTagWrite");
                IntPtr cicodePtr = NativeMethods.GetProcAddress(module, "ctCicode");
                IntPtr findFirstPtr = NativeMethods.GetProcAddress(module, "ctFindFirst");
                IntPtr findNextPtr = NativeMethods.GetProcAddress(module, "ctFindNext");
                IntPtr getPropertyPtr = NativeMethods.GetProcAddress(module, "ctGetProperty");
                IntPtr findClosePtr = NativeMethods.GetProcAddress(module, "ctFindClose");
                string missing = openPtr == IntPtr.Zero ? "ctOpen"
                    : closePtr == IntPtr.Zero ? "ctClose"
                    : readPtr == IntPtr.Zero ? "ctTagRead"
                    : writePtr == IntPtr.Zero ? "ctTagWrite"
                    : cicodePtr == IntPtr.Zero ? "ctCicode"
                    : findFirstPtr == IntPtr.Zero ? "ctFindFirst"
                    : findNextPtr == IntPtr.Zero ? "ctFindNext"
                    : getPropertyPtr == IntPtr.Zero ? "ctGetProperty"
                    : findClosePtr == IntPtr.Zero ? "ctFindClose"
                    : null;
                if (missing != null)
                {
                    uint procGle = (uint)Marshal.GetLastWin32Error();
                    return FailLocked(out detail, out gle, procGle,
                        "CtAPI export '" + missing + "' not found in '" + dllPath + "' (gle=" + procGle + ").");
                }

                _ctOpen = (CtOpenDelegate)Marshal.GetDelegateForFunctionPointer(openPtr, typeof(CtOpenDelegate));
                _ctClose = (CtCloseDelegate)Marshal.GetDelegateForFunctionPointer(closePtr, typeof(CtCloseDelegate));
                _ctTagRead = (CtTagReadDelegate)Marshal.GetDelegateForFunctionPointer(readPtr, typeof(CtTagReadDelegate));
                _ctTagWrite = (CtTagWriteDelegate)Marshal.GetDelegateForFunctionPointer(writePtr, typeof(CtTagWriteDelegate));
                _ctCicode = (CtCicodeDelegate)Marshal.GetDelegateForFunctionPointer(cicodePtr, typeof(CtCicodeDelegate));
                _ctFindFirst = (CtFindFirstDelegate)Marshal.GetDelegateForFunctionPointer(findFirstPtr, typeof(CtFindFirstDelegate));
                _ctFindNext = (CtFindNextDelegate)Marshal.GetDelegateForFunctionPointer(findNextPtr, typeof(CtFindNextDelegate));
                _ctGetProperty = (CtGetPropertyDelegate)Marshal.GetDelegateForFunctionPointer(getPropertyPtr, typeof(CtGetPropertyDelegate));
                _ctFindClose = (CtFindCloseDelegate)Marshal.GetDelegateForFunctionPointer(findClosePtr, typeof(CtFindCloseDelegate));
                _loaded = true;
                detail = null;
                gle = 0;
                return true;
            }
        }

        private bool FailLocked(out string detail, out uint gle, uint failureGle, string failureDetail)
        {
            _loadFailureDetail = failureDetail;
            _loadFailureGle = failureGle;
            detail = failureDetail;
            gle = failureGle;
            return false;
        }

        private void InstallAssemblyResolveLocked(string bin)
        {
            if (_assemblyResolveInstalled)
            {
                return;
            }

            _assemblyResolveInstalled = true;
            string binDirectory = bin;
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
            {
                try
                {
                    string shortName = new AssemblyName(args.Name).Name;
                    if (string.IsNullOrEmpty(shortName)
                        || !shortName.StartsWith("Citect.Platform.", StringComparison.Ordinal))
                    {
                        return null;
                    }

                    string candidate = Path.Combine(binDirectory, shortName + ".dll");
                    return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
                }
                catch (Exception)
                {
                    // Resolve misses are reported by the CLR as load
                    // failures at the native call site, which the
                    // adapter maps; never throw from the handler.
                    return null;
                }
            };
        }

        public IntPtr CtOpen(out uint gle)
        {
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return IntPtr.Zero;
            }

            IntPtr handle = _ctOpen(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0);
            gle = (uint)Marshal.GetLastWin32Error();
            return handle;
        }

        public bool CtClose(IntPtr handle, out uint gle)
        {
            if (handle == IntPtr.Zero || _ctClose == null)
            {
                gle = 0;
                return handle == IntPtr.Zero;
            }

            bool ok = _ctClose(handle);
            gle = (uint)Marshal.GetLastWin32Error();
            return ok;
        }

        public bool CtTagRead(IntPtr handle, string tagName, out string value, out uint gle)
        {
            value = null;
            gle = 0;
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return false;
            }

            // ADR 0016: a too-small buffer fails the read; retry once
            // at 1024 chars before reporting a per-tag failure. The
            // returned string is the engine's verbatim formatted value.
            foreach (int capacity in new[] { InitialBufferChars, RetryBufferChars })
            {
                var buffer = new StringBuilder(capacity);
                bool ok = _ctTagRead(handle, tagName, buffer, (uint)capacity);
                gle = (uint)Marshal.GetLastWin32Error();
                if (ok)
                {
                    value = buffer.ToString().TrimEnd('\0');
                    return true;
                }
            }

            return false;
        }

        public bool CtTagWrite(IntPtr handle, string tagName, string value, out uint gle)
        {
            gle = 0;
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return false;
            }

            // Value forwarded verbatim as an ANSI string (ADR 0016 Lane D
            // proved ctTagWrite on Bool_MotorRun); no coercion here.
            bool ok = _ctTagWrite(handle, tagName, value);
            gle = (uint)Marshal.GetLastWin32Error();
            return ok;
        }

        public uint CtCicode(IntPtr handle, string expression, out string result, out uint gle)
        {
            result = null;
            gle = 0;
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return 0;
            }

            // Synchronous lane (ticket #30): window 0, mode 0, NULL
            // overlapped. The 4096-char buffer is documented on the
            // seam; a longer function result makes the vendor call
            // report failure even though the function executed.
            var buffer = new StringBuilder(CicodeResultBufferChars);
            uint ret = _ctCicode(handle, expression, 0, 0, buffer, (uint)CicodeResultBufferChars, IntPtr.Zero);
            gle = (uint)Marshal.GetLastWin32Error();
            result = buffer.ToString().TrimEnd('\0');
            return ret;
        }

        public IntPtr CtFindFirst(IntPtr handle, string tableName, string filter, out IntPtr hObject, uint flags, out uint gle)
        {
            hObject = IntPtr.Zero;
            gle = 0;
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return IntPtr.Zero;
            }

            // Header order (ctapi.h): ctFindFirst(HANDLE, LPCTSTR, LPCTSTR,
            // HANDLE*, DWORD). A null filter marshals to NULL (= all rows
            // for table searches; the TRNQUERY form always passes NULL).
            IntPtr search = _ctFindFirst(handle, tableName, filter, out hObject, flags);
            gle = (uint)Marshal.GetLastWin32Error();
            return search;
        }

        public bool CtFindNext(IntPtr hSearch, out IntPtr hObject, out uint gle)
        {
            hObject = IntPtr.Zero;
            gle = 0;
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return false;
            }

            bool ok = _ctFindNext(hSearch, out hObject);
            gle = (uint)Marshal.GetLastWin32Error();
            return ok;
        }

        public bool CtGetProperty(IntPtr hObject, string propertyName, out string value, out uint gle)
        {
            value = null;
            gle = 0;
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return false;
            }

            // Header order: ctGetProperty(HANDLE, LPCTSTR, void*, DWORD,
            // DWORD*, DWORD) — buffer + capacity, NULL size pointer,
            // trailing DBTYPE_STR (129). Buffer-growth retry mirrors
            // CtTagRead (256 -> 1024 -> 4096).
            // CRITICAL (spike): on success the gle is stale garbage
            // (observed 87) — return true regardless; callers ignore gle
            // when the call returns TRUE.
            foreach (int capacity in new[] { InitialBufferChars, RetryBufferChars, PropertyBufferChars })
            {
                var buffer = new StringBuilder(capacity);
                bool ok = _ctGetProperty(hObject, propertyName, buffer, (uint)capacity, IntPtr.Zero, DbTypeStr);
                gle = (uint)Marshal.GetLastWin32Error();
                if (ok)
                {
                    value = buffer.ToString().TrimEnd('\0');
                    return true;
                }
            }

            return false;
        }

        public bool CtFindClose(IntPtr hSearch, out uint gle)
        {
            gle = 0;
            string detail;
            uint loadGle;
            if (!EnsureLoaded(out detail, out loadGle))
            {
                gle = loadGle;
                return false;
            }

            if (hSearch == IntPtr.Zero || _ctFindClose == null)
            {
                return hSearch == IntPtr.Zero;
            }

            bool ok = _ctFindClose(hSearch);
            gle = (uint)Marshal.GetLastWin32Error();
            return ok;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate IntPtr CtOpenDelegate(IntPtr computer, IntPtr user, IntPtr password, uint mode);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate bool CtCloseDelegate(IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate bool CtTagReadDelegate(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPStr)] string tagName,
            [MarshalAs(UnmanagedType.LPStr)] StringBuilder buffer,
            uint length);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate bool CtTagWriteDelegate(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPStr)] string tagName,
            [MarshalAs(UnmanagedType.LPStr)] string value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate IntPtr CtFindFirstDelegate(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPStr)] string tableName,
            [MarshalAs(UnmanagedType.LPStr)] string filter,
            out IntPtr hObject,
            uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate bool CtFindNextDelegate(
            IntPtr hSearch,
            out IntPtr hObject);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate bool CtGetPropertyDelegate(
            IntPtr hObject,
            [MarshalAs(UnmanagedType.LPStr)] string propertyName,
            [MarshalAs(UnmanagedType.LPStr)] StringBuilder buffer,
            uint length,
            IntPtr sizePointer,
            uint dbType);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate bool CtFindCloseDelegate(IntPtr hSearch);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]
        private delegate uint CtCicodeDelegate(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPStr)] string expression,
            uint window,
            uint mode,
            [MarshalAs(UnmanagedType.LPStr)] StringBuilder resultBuffer,
            uint length,
            IntPtr overlapped);

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool SetDllDirectory(string lpPathName);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr LoadLibrary(string lpFileName);

            [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
            public static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);
        }
    }
}
