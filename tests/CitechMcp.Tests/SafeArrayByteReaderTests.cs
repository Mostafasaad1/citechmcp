using System;
using System.Runtime.InteropServices;
using CitechMcp.Server.GraphicsBuilder;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #16 SAFEARRAY extraction: a synthetic one-dimensional
    /// VT_UI1 SAFEARRAY (built with oleaut32 SafeArrayCreateVector)
    /// copies out byte-for-byte through
    /// <see cref="SafeArrayByteReader.CopyAndDestroy"/> (which also
    /// destroys it — the test must not touch the pointer afterwards).
    /// </summary>
    public sealed class SafeArrayByteReaderTests
    {
        private const ushort VtUi1 = 17;

        [DllImport("oleaut32.dll")]
        private static extern IntPtr SafeArrayCreateVector(ushort vt, int lLbound, uint cElements);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int SafeArrayAccessData(IntPtr psa, out IntPtr ppvData);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int SafeArrayUnaccessData(IntPtr psa);

        [Fact]
        public void CopiesBytesOutOfSyntheticSafeArray()
        {
            byte[] expected = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF };
            IntPtr psa = SafeArrayCreateVector(VtUi1, 0, (uint)expected.Length);
            Assert.NotEqual(IntPtr.Zero, psa);

            IntPtr data;
            Assert.Equal(0, SafeArrayAccessData(psa, out data));
            try
            {
                Marshal.Copy(expected, 0, data, expected.Length);
            }
            finally
            {
                Assert.Equal(0, SafeArrayUnaccessData(psa));
            }

            byte[] actual = SafeArrayByteReader.CopyAndDestroy(psa);

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void EmptySafeArrayCopiesToEmptyBytes()
        {
            IntPtr psa = SafeArrayCreateVector(VtUi1, 0, 0);
            Assert.NotEqual(IntPtr.Zero, psa);

            byte[] actual = SafeArrayByteReader.CopyAndDestroy(psa);

            Assert.NotNull(actual);
            Assert.Empty(actual);
        }

        [Fact]
        public void NullSafeArrayCopiesToNull()
        {
            Assert.Null(SafeArrayByteReader.CopyAndDestroy(IntPtr.Zero));
        }
    }
}
