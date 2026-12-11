using System;
using System.Runtime.InteropServices;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Copies the bytes out of a one-dimensional byte <c>SAFEARRAY</c>
    /// (ticket #16: the <c>PageGetThumbnail</c> return) via oleaut32
    /// <c>SafeArray*</c> access, then destroys the array. Ownership
    /// contract: the caller hands over its reference — a SAFEARRAY
    /// returned inside a <c>VARIANT</c> is caller-owned after
    /// <c>IDispatch::Invoke</c>, so <see cref="CopyAndDestroy"/> always
    /// destroys it exactly once (also on the unsupported-shape path)
    /// and the caller must not touch the pointer afterwards. Null in,
    /// null out. Extracted as its own unit so tests can drive it with
    /// a synthetic SAFEARRAY built by <c>SafeArrayCreateVector</c>.
    /// </summary>
    internal static class SafeArrayByteReader
    {
        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern uint SafeArrayGetDim(IntPtr psa);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int SafeArrayGetLBound(IntPtr psa, uint nDim, out int plLbound);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int SafeArrayGetUBound(IntPtr psa, uint nDim, out int plUBound);

        // NOTE: there is no SafeArrayGetElemSize export in oleaut32
        // (entry-point lookup fails at runtime); the element size is
        // the cbElements field of the SAFEARRAY header — x86 layout:
        // cDims(USHORT)@0, fFeatures(USHORT)@2, cbElements(ULONG)@4,
        // cLocks(ULONG)@8, pvData(ptr)@12, rgsabound[{cElements,
        // lLbound}]@16. This server is x86-only, so the offsets hold.

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int SafeArrayAccessData(IntPtr psa, out IntPtr ppvData);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int SafeArrayUnaccessData(IntPtr psa);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int SafeArrayDestroy(IntPtr psa);

        public static byte[] CopyAndDestroy(IntPtr psa)
        {
            if (psa == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                uint dim = SafeArrayGetDim(psa);
                if (dim != 1)
                {
                    throw new ComInvocationException("SAFEARRAY", unchecked((int)0x80020005),
                        "Unsupported SAFEARRAY shape: expected a 1-dimensional byte array but got " + dim + " dimension(s).");
                }

                uint elemSize = (uint)Marshal.ReadInt32(psa, 4); // SAFEARRAY.cbElements (see note above)
                if (elemSize != 1)
                {
                    throw new ComInvocationException("SAFEARRAY", unchecked((int)0x80020005),
                        "Unsupported SAFEARRAY element size " + elemSize + "; expected single-byte elements (VT_UI1/VT_I1).");
                }

                int lbound;
                int ubound;
                int boundHr = SafeArrayGetLBound(psa, 1, out lbound);
                if (boundHr != 0) throw new ComInvocationException("SafeArrayGetLBound", boundHr);
                boundHr = SafeArrayGetUBound(psa, 1, out ubound);
                if (boundHr != 0) throw new ComInvocationException("SafeArrayGetUBound", boundHr);
                long count = (long)ubound - lbound + 1;
                if (count <= 0)
                {
                    return new byte[0];
                }

                if (count > int.MaxValue)
                {
                    throw new ComInvocationException("SAFEARRAY", unchecked((int)0x80020005),
                        "SAFEARRAY byte count " + count + " exceeds the maximum supported preview size.");
                }

                IntPtr data;
                int hr = SafeArrayAccessData(psa, out data);
                if (hr != 0)
                {
                    throw new ComInvocationException("SafeArrayAccessData", hr);
                }

                try
                {
                    var bytes = new byte[(int)count];
                    Marshal.Copy(data, bytes, 0, bytes.Length);
                    return bytes;
                }
                finally
                {
                    SafeArrayUnaccessData(psa);
                }
            }
            finally
            {
                SafeArrayDestroy(psa);
            }
        }
    }
}
