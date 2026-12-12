using System;
using System.Runtime.InteropServices;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Best-effort clipboard image read for the
    /// <c>PageThumbnailToClipboard</c> preview lane (ticket #16): after
    /// the Builder copies a thumbnail of the current <b>Graphics
    /// Page</b> to the clipboard, this reads a <c>CF_DIBV5</c> /
    /// <c>CF_DIB</c> payload and re-wraps it as a standalone BMP file
    /// (14-byte <c>BITMAPFILEHEADER</c> + the DIB header/palette/pixels
    /// verbatim). Must run on an STA thread (the bridge's COM queue
    /// thread satisfies this). Returns null when the clipboard cannot
    /// be opened, holds no DIB format, or the payload is malformed —
    /// the caller treats null as a failed lane, never an exception.
    /// A <c>CF_BITMAP</c>-only payload (raw GDI handle) is not read:
    /// no GDI object plumbing is added for a lane the evidenced
    /// thumbnail member populates as DIB; if a future Builder build
    /// changes that, the lane simply fails to <c>preview_failed</c>.
    /// </summary>
    internal static class ClipboardImageReader
    {
        private const uint CfDib = 8;
        private const uint CfDibV5 = 17;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", EntryPoint = "IsClipboardFormatAvailable", SetLastError = true)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint format);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr GlobalSize(IntPtr hMem);

        public static byte[] ReadDibAsBmp()
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                return null;
            }

            try
            {
                uint format = IsClipboardFormatAvailable(CfDibV5) ? CfDibV5 : (IsClipboardFormatAvailable(CfDib) ? CfDib : (uint)0);
                if (format == 0)
                {
                    return null;
                }

                IntPtr handle = GetClipboardData(format);
                if (handle == IntPtr.Zero)
                {
                    return null;
                }

                IntPtr locked = GlobalLock(handle);
                if (locked == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    long size = (long)GlobalSize(handle).ToUInt64();
                    if (size < 40)
                    {
                        return null;
                    }

                    var dib = new byte[size];
                    Marshal.Copy(locked, dib, 0, dib.Length);
                    return WrapDibAsBmp(dib);
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }

        /// <summary>
        /// Wraps a raw DIB (BITMAPINFOHEADER or BITMAPV5HEADER plus
        /// color table plus pixel bits) in a BMP file header. Pure
        /// byte logic, kept internal-static for testability; returns
        /// null for malformed headers.
        /// </summary>
        internal static byte[] WrapDibAsBmp(byte[] dib)
        {
            if (dib == null || dib.Length < 40)
            {
                return null;
            }

            int headerSize = BitConverter.ToInt32(dib, 0);
            if (headerSize < 40 || headerSize > dib.Length)
            {
                return null;
            }

            short bitCount = BitConverter.ToInt16(dib, 14);
            uint compression = BitConverter.ToUInt32(dib, 16);
            uint colorsUsed = BitConverter.ToUInt32(dib, 32);
            long paletteEntries = colorsUsed != 0
                ? (long)colorsUsed
                : (bitCount > 0 && bitCount <= 8 ? (long)(1 << bitCount) : 0L);
            long paletteBytes = paletteEntries * 4;
            if (compression == 3)
            {
                paletteBytes += 12; // BI_BITFIELDS masks follow the 40-byte header
            }

            long dataOffsetLong = 14L + headerSize + paletteBytes;
            if (dataOffsetLong < 0 || dataOffsetLong > int.MaxValue || dataOffsetLong > dib.Length)
            {
                return null;
            }

            int dataOffset = (int)dataOffsetLong;
            var bmp = new byte[14 + dib.Length];
            bmp[0] = (byte)'B';
            bmp[1] = (byte)'M';
            BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
            BitConverter.GetBytes(dataOffset).CopyTo(bmp, 10);
            Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
            return bmp;
        }
    }
}
