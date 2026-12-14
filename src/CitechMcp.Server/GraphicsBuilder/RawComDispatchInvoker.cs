using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Production <see cref="IComInvoker"/>: manual late-bound
    /// <c>IDispatch</c> against <c>GraphicsBuilder.Application</c>.
    /// Member names are resolved with <c>GetIDsOfNames</c> (cached per
    /// application object) and invoked with hand-built
    /// <c>VARIANT</c>/<c>DISPPARAMS</c> buffers (x86 layout: 16-byte
    /// <c>VARIANT</c>). C# <c>dynamic</c> binding is deliberately not
    /// used: the runtime's type-library cache builder throws on the
    /// duplicate member names shared by <c>IGraphicsBuilder</c> and
    /// <c>IGraphicsBuilder2</c> (proven by the COM spike, ADR 0007).
    /// Every call must run on the bridge's single STA thread.
    /// </summary>
    public sealed class RawComDispatchInvoker : IComInvoker
    {
        public const string ProgId = "GraphicsBuilder.Application";

        private const short VtEmpty = 0;
        private const short VtI2 = 2;
        private const short VtI4 = 3;
        private const short VtR8 = 5;
        private const short VtBstr = 8;
        private const short VtBool = 11;
        private const short VtI1 = 16;
        private const short VtUi1 = 17;
        private const short VtSafeArray = 27;
        private const short VtArray = 0x2000;
        private const short VtByRef = 0x4000;
        private const int VariantSize = 16;
        private const int DispParamsSize = 16;
        private const int ExcepInfoSize = 32;
        private const uint LcidSystemDefault = 0x400;
        private const short DispatchMethod = 1;

        /// <summary><c>DISPATCH_PROPERTYPUT</c> wFlags (ticket #15, ADR 0008).</summary>
        private const short DispatchPropertyPut = 4;

        /// <summary><c>DISPATCH_PROPERTYGET</c> wFlags (ticket #17 Phase M: true-property reads).</summary>
        private const short DispatchPropertyGet = 2;

        /// <summary><c>DISPID_PROPERTYPUT</c>: the named-argument dispid carrying a property-put value.</summary>
        private const int DispIdPropertyPut = -3;

        private readonly Dictionary<string, int> _dispIdCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private object _cachedApplication;

        [ComImport]
        [Guid("00020400-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDispatchRaw
        {
            [PreserveSig] int GetTypeInfoCount(out uint pctinfo);

            [PreserveSig] int GetTypeInfo(uint itinfo, uint lcid, out IntPtr pptinfo);

            [PreserveSig] int GetIDsOfNames(ref Guid riid, IntPtr rgszNames, uint cNames, uint lcid, IntPtr rgDispId);

            [PreserveSig] int Invoke(int dispIdMember, ref Guid riid, uint lcid, short wFlags, IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, out uint puArgErr);
        }

        public object BindActiveApplication()
        {
            try
            {
                return Marshal.GetActiveObject(ProgId);
            }
            catch (Exception ex)
            {
                throw new ComInvocationException("GetActiveObject(" + ProgId + ")", ex.HResult, ex.Message);
            }
        }

        public object LaunchApplication()
        {
            try
            {
                Type type = Type.GetTypeFromProgID(ProgId);
                if (type == null)
                {
                    throw new ComInvocationException("CoCreateInstance(" + ProgId + ")", unchecked((int)0x800401F3), "ProgID not registered (CO_E_CLASSNOTREG).");
                }

                return Activator.CreateInstance(type);
            }
            catch (ComInvocationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ComInvocationException("CoCreateInstance(" + ProgId + ")", ex.HResult, ex.Message);
            }
        }

        public ComInvocationResult Invoke(object application, string member, object[] args)
        {
            if (application == null) throw new ArgumentNullException("application");
            if (member == null) throw new ArgumentNullException("member");

            IDispatchRaw dispatch = (IDispatchRaw)application;
            int dispId = ResolveDispId(dispatch, application, member);
            int count = args != null ? args.Length : 0;

            IntPtr rgvarg = Marshal.AllocCoTaskMem(Math.Max(1, count * VariantSize));
            IntPtr dispParams = Marshal.AllocCoTaskMem(DispParamsSize);
            IntPtr pResult = Marshal.AllocCoTaskMem(VariantSize);
            IntPtr pExcepInfo = Marshal.AllocCoTaskMem(ExcepInfoSize);
            var slots = new List<IntPtr>();
            var inBstrs = new List<IntPtr>();
            try
            {
                Zero(pExcepInfo, ExcepInfoSize);
                for (int i = 0; i < count; i++)
                {
                    object arg = args[count - 1 - i];
                    WriteArgument(rgvarg + i * VariantSize, arg, slots, inBstrs);
                }

                Marshal.WriteIntPtr(dispParams, 0, rgvarg);
                Marshal.WriteIntPtr(dispParams, IntPtr.Size, IntPtr.Zero);
                Marshal.WriteInt32(dispParams, 2 * IntPtr.Size, count);
                Marshal.WriteInt32(dispParams, 2 * IntPtr.Size + 4, 0);
                WriteVariant(pResult, VtEmpty, 0);

                Guid iid = Guid.Empty;
                uint argErr;
                int hr = dispatch.Invoke(dispId, ref iid, LcidSystemDefault, DispatchMethod, dispParams, pResult, pExcepInfo, out argErr);
                if (hr != 0)
                {
                    string description = ReadExcepInfoDescription(pExcepInfo);
                    throw new ComInvocationException(member, hr, description, argErr);
                }

                object returnValue = ReadVariantValue(pResult, member);
                object[] outs = new object[count];
                for (int i = 0; i < count; i++)
                {
                    if (ComOut.IsOut(args[i]))
                    {
                        outs[i] = ReadOutValue(rgvarg + (count - 1 - i) * VariantSize, args[i]);
                    }
                }

                return new ComInvocationResult(returnValue, outs);
            }
            finally
            {
                for (int i = 0; i < inBstrs.Count; i++) Marshal.FreeBSTR(inBstrs[i]);
                for (int i = 0; i < slots.Count; i++) Marshal.FreeCoTaskMem(slots[i]);
                Marshal.FreeCoTaskMem(rgvarg);
                Marshal.FreeCoTaskMem(dispParams);
                Marshal.FreeCoTaskMem(pResult);
                Marshal.FreeCoTaskMem(pExcepInfo);
            }
        }

        public ComInvocationResult InvokePropertyPut(object application, string member, object value)
        {
            if (application == null) throw new ArgumentNullException("application");
            if (member == null) throw new ArgumentNullException("member");

            IDispatchRaw dispatch = (IDispatchRaw)application;
            int dispId = ResolveDispId(dispatch, application, member);

            IntPtr rgvarg = Marshal.AllocCoTaskMem(VariantSize);
            IntPtr namedArgs = Marshal.AllocCoTaskMem(IntPtr.Size);
            IntPtr dispParams = Marshal.AllocCoTaskMem(DispParamsSize);
            IntPtr pResult = Marshal.AllocCoTaskMem(VariantSize);
            IntPtr pExcepInfo = Marshal.AllocCoTaskMem(ExcepInfoSize);
            var slots = new List<IntPtr>();
            var inBstrs = new List<IntPtr>();
            try
            {
                Zero(pExcepInfo, ExcepInfoSize);
                WriteArgument(rgvarg, value, slots, inBstrs);
                Marshal.WriteInt32(namedArgs, 0, DispIdPropertyPut);
                Marshal.WriteIntPtr(dispParams, 0, rgvarg);
                Marshal.WriteIntPtr(dispParams, IntPtr.Size, namedArgs);
                Marshal.WriteInt32(dispParams, 2 * IntPtr.Size, 1);
                Marshal.WriteInt32(dispParams, 2 * IntPtr.Size + 4, 1);
                WriteVariant(pResult, VtEmpty, 0);

                Guid iid = Guid.Empty;
                uint argErr;
                int hr = dispatch.Invoke(dispId, ref iid, LcidSystemDefault, DispatchPropertyPut, dispParams, pResult, pExcepInfo, out argErr);
                if (hr != 0)
                {
                    string description = ReadExcepInfoDescription(pExcepInfo);
                    throw new ComInvocationException(member, hr, description, argErr);
                }

                return new ComInvocationResult(null, new object[0]);
            }
            finally
            {
                for (int i = 0; i < inBstrs.Count; i++) Marshal.FreeBSTR(inBstrs[i]);
                for (int i = 0; i < slots.Count; i++) Marshal.FreeCoTaskMem(slots[i]);
                Marshal.FreeCoTaskMem(rgvarg);
                Marshal.FreeCoTaskMem(namedArgs);
                Marshal.FreeCoTaskMem(dispParams);
                Marshal.FreeCoTaskMem(pResult);
                Marshal.FreeCoTaskMem(pExcepInfo);
            }
        }

        public ComInvocationResult InvokePropertyGet(object application, string member)
        {
            if (application == null) throw new ArgumentNullException("application");
            if (member == null) throw new ArgumentNullException("member");

            IDispatchRaw dispatch = (IDispatchRaw)application;
            int dispId = ResolveDispId(dispatch, application, member);

            IntPtr rgvarg = Marshal.AllocCoTaskMem(VariantSize);
            IntPtr dispParams = Marshal.AllocCoTaskMem(DispParamsSize);
            IntPtr pResult = Marshal.AllocCoTaskMem(VariantSize);
            IntPtr pExcepInfo = Marshal.AllocCoTaskMem(ExcepInfoSize);
            try
            {
                Zero(pExcepInfo, ExcepInfoSize);
                Marshal.WriteIntPtr(dispParams, 0, rgvarg);
                Marshal.WriteIntPtr(dispParams, IntPtr.Size, IntPtr.Zero);
                Marshal.WriteInt32(dispParams, 2 * IntPtr.Size, 0);
                Marshal.WriteInt32(dispParams, 2 * IntPtr.Size + 4, 0);
                WriteVariant(pResult, VtEmpty, 0);

                Guid iid = Guid.Empty;
                uint argErr;
                int hr = dispatch.Invoke(dispId, ref iid, LcidSystemDefault, DispatchPropertyGet, dispParams, pResult, pExcepInfo, out argErr);
                if (hr != 0)
                {
                    string description = ReadExcepInfoDescription(pExcepInfo);
                    throw new ComInvocationException(member, hr, description, argErr);
                }

                object returnValue = ReadVariantValue(pResult, member);
                return new ComInvocationResult(returnValue, new object[0]);
            }
            finally
            {
                Marshal.FreeCoTaskMem(rgvarg);
                Marshal.FreeCoTaskMem(dispParams);
                Marshal.FreeCoTaskMem(pResult);
                Marshal.FreeCoTaskMem(pExcepInfo);
            }
        }

        private int ResolveDispId(IDispatchRaw dispatch, object application, string member)
        {
            if (!ReferenceEquals(_cachedApplication, application))
            {
                _dispIdCache.Clear();
                _cachedApplication = application;
            }

            int id;
            if (_dispIdCache.TryGetValue(member, out id))
            {
                return id;
            }

            IntPtr namePtr = Marshal.StringToCoTaskMemUni(member);
            IntPtr namesPtr = Marshal.AllocCoTaskMem(IntPtr.Size);
            IntPtr idsPtr = Marshal.AllocCoTaskMem(IntPtr.Size);
            try
            {
                Marshal.WriteIntPtr(namesPtr, 0, namePtr);
                Guid iid = Guid.Empty;
                int hr = dispatch.GetIDsOfNames(ref iid, namesPtr, 1, LcidSystemDefault, idsPtr);
                if (hr == unchecked((int)0x8002000B))
                {
                    hr = dispatch.GetIDsOfNames(ref iid, namesPtr, 1, 0x409, idsPtr);
                }

                if (hr != 0)
                {
                    throw new ComInvocationException("GetIDsOfNames(" + member + ")", hr, null);
                }

                id = Marshal.ReadInt32(idsPtr);
                _dispIdCache[member] = id;
                return id;
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePtr);
                Marshal.FreeCoTaskMem(namesPtr);
                Marshal.FreeCoTaskMem(idsPtr);
            }
        }

        internal static void WriteArgument(IntPtr variant, object arg, List<IntPtr> slots, List<IntPtr> inBstrs)
        {
            if (arg is string)
            {
                IntPtr bstr = Marshal.StringToBSTR((string)arg);
                inBstrs.Add(bstr);
                WriteVariant(variant, VtBstr, bstr.ToInt64());
            }
            else if (arg is short)
            {
                WriteVariant(variant, VtI2, (short)arg);
            }
            else if (arg is int)
            {
                WriteVariant(variant, VtI4, (int)arg);
            }
            else if (arg is bool)
            {
                WriteVariant(variant, VtBool, (bool)arg ? -1 : 0);
            }
            else if (arg is double)
            {
                WriteVariant(variant, VtR8, BitConverter.DoubleToInt64Bits((double)arg));
            }
            else if (arg is float)
            {
                WriteVariant(variant, VtR8, BitConverter.DoubleToInt64Bits((double)(float)arg));
            }
            else if (arg is ComOut.StringMarker)
            {
                IntPtr slot = Marshal.AllocCoTaskMem(IntPtr.Size);
                slots.Add(slot);
                Marshal.WriteIntPtr(slot, 0, IntPtr.Zero);
                WriteVariant(variant, (short)(VtBstr | VtByRef), slot.ToInt64());
            }
            else if (arg is ComOut.Int16Marker)
            {
                IntPtr slot = Marshal.AllocCoTaskMem(2);
                slots.Add(slot);
                Marshal.WriteInt16(slot, 0, 0);
                WriteVariant(variant, (short)(VtI2 | VtByRef), slot.ToInt64());
            }
            else if (arg is ComOut.Int32Marker)
            {
                IntPtr slot = Marshal.AllocCoTaskMem(4);
                slots.Add(slot);
                Marshal.WriteInt32(slot, 0, 0);
                WriteVariant(variant, (short)(VtI4 | VtByRef), slot.ToInt64());
            }
            else if (arg is ComOut.BoolMarker)
            {
                IntPtr slot = Marshal.AllocCoTaskMem(2);
                slots.Add(slot);
                Marshal.WriteInt16(slot, 0, 0);
                WriteVariant(variant, (short)(VtBool | VtByRef), slot.ToInt64());
            }
            else if (arg is ComOut.DoubleMarker)
            {
                IntPtr slot = Marshal.AllocCoTaskMem(8);
                slots.Add(slot);
                Marshal.WriteInt64(slot, 0, 0);
                WriteVariant(variant, (short)(VtR8 | VtByRef), slot.ToInt64());
            }
            else if (arg == null)
            {
                WriteVariant(variant, VtEmpty, 0);
            }
            else
            {
                throw new ComInvocationException("Invoke", unchecked((int)0x80070057), "Unsupported dispatch argument type " + arg.GetType().FullName + ".");
            }
        }

        internal static object ReadOutValue(IntPtr variant, object marker)
        {
            IntPtr slot = new IntPtr(Marshal.ReadInt32(variant, 8));
            if (marker is ComOut.StringMarker)
            {
                IntPtr bstr = Marshal.ReadIntPtr(slot);
                if (bstr == IntPtr.Zero) return null;
                string value = Marshal.PtrToStringBSTR(bstr);
                Marshal.FreeBSTR(bstr);
                return value;
            }

            if (marker is ComOut.Int16Marker) return Marshal.ReadInt16(slot);
            if (marker is ComOut.Int32Marker) return Marshal.ReadInt32(slot);
            if (marker is ComOut.BoolMarker) return Marshal.ReadInt16(slot) != 0;
            if (marker is ComOut.DoubleMarker) return BitConverter.Int64BitsToDouble(Marshal.ReadInt64(slot));
            return null;
        }

        internal static object ReadVariantValue(IntPtr variant, string member)
        {
            short vt = Marshal.ReadInt16(variant, 0);
            switch (vt)
            {
                case VtEmpty:
                    return null;
                case VtI2:
                    return Marshal.ReadInt16(variant, 8);
                case VtI4:
                    return Marshal.ReadInt32(variant, 8);
                case VtR8:
                    return BitConverter.Int64BitsToDouble(Marshal.ReadInt64(variant, 8));
                case VtBool:
                    return Marshal.ReadInt16(variant, 8) != 0;
                case VtBstr:
                    {
                        IntPtr bstr = new IntPtr(Marshal.ReadInt32(variant, 8));
                        if (bstr == IntPtr.Zero) return null;
                        string value = Marshal.PtrToStringBSTR(bstr);
                        Marshal.FreeBSTR(bstr);
                        return value;
                    }
                // SAFEARRAY byte returns (ticket #16 PageGetThumbnail): the
                // TLB models the return as VT_SAFEARRAY; Automation wire
                // form is VT_ARRAY|VT_UI1 (signed VT_ARRAY|VT_I1 accepted
                // too — single-byte elements copy identically). The
                // returned SAFEARRAY is caller-owned: copy out, then
                // destroy exactly once (SafeArrayByteReader contract).
                case (short)(VtArray | VtUi1):
                case (short)(VtArray | VtI1):
                case VtSafeArray:
                    {
                        IntPtr psa = new IntPtr(Marshal.ReadInt32(variant, 8));
                        if (psa == IntPtr.Zero) return null;
                        return SafeArrayByteReader.CopyAndDestroy(psa);
                    }
                default:
                    throw new ComInvocationException(member, unchecked((int)0x80020005), "Unsupported return VARTYPE " + vt + ".");
            }
        }

        private static string ReadExcepInfoDescription(IntPtr pExcepInfo)
        {
            // EXCEPINFO (x86): wCode@0, bstrSource@4, bstrDescription@8, bstrHelpFile@12.
            // All BSTRs are caller-owned after Invoke; copy then free each.
            string copy = null;
            for (int offset = 4; offset <= 12; offset += 4)
            {
                IntPtr bstr = new IntPtr(Marshal.ReadInt32(pExcepInfo, offset));
                if (bstr != IntPtr.Zero)
                {
                    if (offset == 8) copy = Marshal.PtrToStringBSTR(bstr);
                    Marshal.FreeBSTR(bstr);
                }
            }

            if (string.IsNullOrEmpty(copy))
            {
                // Ticket #61 live evidence: Citect's VB6 components often
                // raise DISP_E_EXCEPTION with no BSTR description (e.g.
                // PageThumbnailToClipboard 0x80020009 in the V3.3 gate),
                // leaving the failure undiagnosable. The EXCEPINFO scode
                // (offset 28, x86 layout) carries the VB error number.
                int scode = Marshal.ReadInt32(pExcepInfo, 28);
                if (scode != 0)
                {
                    copy = "scode=0x" + scode.ToString("X8");
                }
            }

            return copy;
        }

        internal static void WriteVariant(IntPtr variant, short vt, long unionValue)
        {
            Marshal.WriteInt16(variant, 0, vt);
            Marshal.WriteInt16(variant, 2, 0);
            Marshal.WriteInt16(variant, 4, 0);
            Marshal.WriteInt16(variant, 6, 0);
            Marshal.WriteInt64(variant, 8, unionValue);
        }

        private static void Zero(IntPtr ptr, int bytes)
        {
            for (int i = 0; i < bytes; i += 2) Marshal.WriteInt16(ptr, i, 0);
            if ((bytes & 1) != 0) Marshal.WriteByte(ptr, bytes - 1, 0);
        }
    }
}
