using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using CitechMcp.Server.GraphicsBuilder;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #44 (ADR-0020 Addendum §7): VT_R8 double in/out support
    /// in the manual IDispatch invoker. Marshalling is exercised
    /// directly against native buffers (no COM server is launched);
    /// every allocated buffer/slot is freed by the test, mirroring the
    /// invoker's finally-cleanup contract.
    /// </summary>
    public sealed class RawComDispatchInvokerTests
    {
        private const int VariantSize = 16;

        [Fact]
        public void ComOutDoubleIsRecognizedAsOutParameter()
        {
            Assert.True(ComOut.IsOut(ComOut.Double()));
            Assert.True(ComOut.IsOut(ComOut.Str()));
            Assert.False(ComOut.IsOut(1.5));
            Assert.False(ComOut.IsOut(null));
        }

        [Fact]
        public void DoubleArgumentWritesVtR8WithExactBits()
        {
            IntPtr variant = Marshal.AllocCoTaskMem(VariantSize);
            var slots = new List<IntPtr>();
            var bstrs = new List<IntPtr>();
            try
            {
                RawComDispatchInvoker.WriteArgument(variant, 9.5, slots, bstrs);

                Assert.Equal(5, Marshal.ReadInt16(variant, 0)); // VT_R8
                Assert.Equal(
                    BitConverter.DoubleToInt64Bits(9.5),
                    Marshal.ReadInt64(variant, 8));
                Assert.Empty(slots);
            }
            finally
            {
                FreeAll(slots, bstrs);
                Marshal.FreeCoTaskMem(variant);
            }
        }

        [Fact]
        public void DoubleRoundTripsThroughVariantReturnValue()
        {
            IntPtr variant = Marshal.AllocCoTaskMem(VariantSize);
            var slots = new List<IntPtr>();
            var bstrs = new List<IntPtr>();
            try
            {
                RawComDispatchInvoker.WriteArgument(variant, -2.25, slots, bstrs);
                object value = RawComDispatchInvoker.ReadVariantValue(variant, "Probe");
                Assert.IsType<double>(value);
                Assert.Equal(-2.25, (double)value);
            }
            finally
            {
                FreeAll(slots, bstrs);
                Marshal.FreeCoTaskMem(variant);
            }
        }

        [Fact]
        public void ComOutDoubleWritesByRefR8SlotAndReadsBackServerValue()
        {
            IntPtr variant = Marshal.AllocCoTaskMem(VariantSize);
            var slots = new List<IntPtr>();
            var bstrs = new List<IntPtr>();
            try
            {
                object marker = ComOut.Double();
                RawComDispatchInvoker.WriteArgument(variant, marker, slots, bstrs);

                Assert.Equal(0x4005, Marshal.ReadInt16(variant, 0)); // VT_R8 | VT_BYREF
                Assert.Single(slots);
                IntPtr slot = slots[0];
                Assert.Equal(slot.ToInt32(), Marshal.ReadInt32(variant, 8));

                // Simulate the COM server writing [out] 1.5 then 9.5
                // into the pointed-to 8-byte slot.
                Marshal.WriteInt64(slot, 0, BitConverter.DoubleToInt64Bits(1.5));
                object value = RawComDispatchInvoker.ReadOutValue(variant, marker);
                Assert.IsType<double>(value);
                Assert.Equal(1.5, (double)value);

                Marshal.WriteInt64(slot, 0, BitConverter.DoubleToInt64Bits(-0.75));
                Assert.Equal(-0.75, (double)RawComDispatchInvoker.ReadOutValue(variant, marker));
            }
            finally
            {
                FreeAll(slots, bstrs);
                Marshal.FreeCoTaskMem(variant);
            }
        }

        [Fact]
        public void ComInvocationResultTypedOutHelpersReadDoublesAndScalars()
        {
            var result = new ComInvocationResult(null, new object[]
            {
                (short)12, 123456, true, 9.5, null, "text"
            });

            Assert.Equal((short)12, result.OutInt16(0).Value);
            Assert.Equal(123456, result.OutInt32(1).Value);
            Assert.True(result.OutBool(2).Value);
            Assert.Equal(9.5, result.OutDouble(3).Value);
            Assert.Null(result.OutDouble(4));
            Assert.Null(result.OutInt32(99));
            Assert.Null(result.OutDouble(5));
            Assert.Equal(9.5, result.Out(3));
        }

        [Fact]
        public void UnsupportedArgumentTypeStillFailsFast()
        {
            IntPtr variant = Marshal.AllocCoTaskMem(VariantSize);
            var slots = new List<IntPtr>();
            var bstrs = new List<IntPtr>();
            try
            {
                Assert.Throws<ComInvocationException>(
                    delegate { RawComDispatchInvoker.WriteArgument(variant, new object(), slots, bstrs); });
            }
            finally
            {
                FreeAll(slots, bstrs);
                Marshal.FreeCoTaskMem(variant);
            }
        }

        private static void FreeAll(List<IntPtr> slots, List<IntPtr> bstrs)
        {
            foreach (IntPtr bstr in bstrs) Marshal.FreeBSTR(bstr);
            foreach (IntPtr slot in slots) Marshal.FreeCoTaskMem(slot);
        }
    }
}
