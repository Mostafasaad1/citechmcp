using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// One live slot of a Citect library directory (ADR-0019 Spike B
    /// addendum): the object <see cref="Name"/> (32 CP1252 bytes at
    /// record offset +2, read to the first NUL), the raw <see cref="Flags"/>
    /// u16, and the body offset/size the directory points at. Bodies are
    /// never read for cataloguing; the offsets are carried for callers
    /// that may need them later. <see cref="Index"/> is the directory
    /// slot position.
    /// </summary>
    public sealed class CitectLibraryDirectoryEntry
    {
        public string Name { get; set; }

        public ushort Flags { get; set; }

        public int Index { get; set; }

        public long BodyOffset { get; set; }

        public long BodySize { get; set; }
    }

    /// <summary>
    /// Offline binary directory reader for Citect
    /// <c>.ctt</c>/<c>.ctl</c>/<c>.ctm</c> library containers (ADR-0019
    /// Spike B addendum, proven across all 186 library files in the 10
    /// system projects):
    ///
    ///   * 16-byte header: <c>09 00 0C 00</c>, 8 timestamp bytes, u32 at
    ///     offset 12 = directory capacity in slots (including empty
    ///     trailing slots).
    ///   * Directory records: 42 bytes each from offset 16 — u16 flags
    ///     (byte 0: 1 = live slot, 0 = empty; byte 1: exactly one slot
    ///     per file carries 1, semantics unproven — ignored), object
    ///     name 32 bytes CP1252 null-padded at +2 (read to first NUL),
    ///     u32 body offset at +34, u32 body size at +38.
    ///   * Live-entry rule: name non-empty and flags byte 0 = 1 (they
    ///     coincide in every file inspected).
    ///
    /// Only the header + directory bytes are ever read — never the
    /// bodies. Truncated, malformed, or non-library input yields the
    /// live prefix read so far (or an empty list) and never throws, so
    /// callers can safely run this over any <c>.ct*</c> file, real or
    /// synthetic. Directory order is not body order; slot order is
    /// preserved as stored.
    /// </summary>
    public static class CitectLibraryDirectoryReader
    {
        private const int HeaderLength = 16;
        private const int RecordLength = 42;
        private const int CapacityOffset = 12;
        private const int NameOffset = 2;
        private const int NameLength = 32;
        private const int BodyOffsetOffset = 34;
        private const int BodySizeOffset = 38;

        private static readonly Encoding Cp1252 = Encoding.GetEncoding(1252);

        /// <summary>
        /// Parses live directory entries from an in-memory buffer
        /// (real file bytes or a synthetic test buffer). Null, short,
        /// wrong-magic, or truncated input returns the live prefix (or
        /// an empty list) without throwing; a capacity larger than the
        /// buffer simply stops at the available records.
        /// </summary>
        public static List<CitectLibraryDirectoryEntry> ParseDirectoryEntries(byte[] bytes)
        {
            var entries = new List<CitectLibraryDirectoryEntry>();
            if (bytes == null || bytes.Length < HeaderLength || !IsLibraryHeader(bytes))
            {
                return entries;
            }

            uint capacity = BitConverter.ToUInt32(bytes, CapacityOffset);
            long available = (bytes.Length - HeaderLength) / RecordLength;
            long toConsider = Math.Min((long)capacity, available);
            for (long slot = 0; slot < toConsider; slot++)
            {
                int offset = HeaderLength + ((int)slot * RecordLength);
                CitectLibraryDirectoryEntry entry = ParseRecord(bytes, offset, (int)slot);
                if (entry != null)
                {
                    entries.Add(entry);
                }
            }

            return entries;
        }

        /// <summary>
        /// Reads the 16-byte header plus <c>capacity x 42</c> directory
        /// bytes from a stream — never the bodies that follow. The
        /// stream is left open and positioned wherever reading stopped.
        /// A truncated stream stops at the last full record.
        /// </summary>
        public static List<CitectLibraryDirectoryEntry> ReadDirectoryEntries(Stream stream)
        {
            var entries = new List<CitectLibraryDirectoryEntry>();
            if (stream == null)
            {
                return entries;
            }

            byte[] header = new byte[HeaderLength];
            if (ReadExactly(stream, header, HeaderLength) < HeaderLength || !IsLibraryHeader(header))
            {
                return entries;
            }

            uint capacity = BitConverter.ToUInt32(header, CapacityOffset);
            byte[] record = new byte[RecordLength];
            for (long slot = 0; slot < capacity; slot++)
            {
                if (ReadExactly(stream, record, RecordLength) < RecordLength)
                {
                    break;
                }

                CitectLibraryDirectoryEntry entry = ParseRecord(record, 0, (int)slot);
                if (entry != null)
                {
                    entries.Add(entry);
                }
            }

            return entries;
        }

        /// <summary>
        /// Reads the directory of a <c>.ct*</c> library file from disk
        /// (header + directory bytes only). Missing, unreadable,
        /// truncated, or non-library files return an empty list rather
        /// than throwing, so a stray or locked library file cannot
        /// break a catalog build.
        /// </summary>
        public static List<CitectLibraryDirectoryEntry> ReadDirectoryEntries(string filePath)
        {
            IReadOnlyList<CitectLibraryDirectoryEntry> entries;
            string error;
            TryReadDirectoryEntries(filePath, out entries, out error);
            return entries != null ? new List<CitectLibraryDirectoryEntry>(entries) : new List<CitectLibraryDirectoryEntry>();
        }

        /// <summary>
        /// Reads the directory of a <c>.ct*</c> library file from disk,
        /// reporting whether the file could be opened at all. Returns
        /// false (with <paramref name="error"/> set and empty
        /// <paramref name="entries"/>) when the file cannot be opened
        /// (<see cref="IOException"/>/<see cref="UnauthorizedAccessException"/>),
        /// so callers building a catalog can warn and avoid caching a
        /// degraded snapshot poisoned by a transient lock. A readable
        /// but non-library file returns true with an empty list. The
        /// file is opened with
        /// <c>FileShare.ReadWrite | FileShare.Delete</c> so a concurrent
        /// Graphics Builder/Studio open never causes a sharing violation.
        /// </summary>
        public static bool TryReadDirectoryEntries(string filePath, out IReadOnlyList<CitectLibraryDirectoryEntry> entries, out string error)
        {
            entries = new List<CitectLibraryDirectoryEntry>();
            error = null;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "File path is null or empty.";
                return false;
            }

            try
            {
                using (FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    entries = ReadDirectoryEntries(stream);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException
                || ex is UnauthorizedAccessException
                || ex is ArgumentException
                || ex is NotSupportedException
                || ex is System.Security.SecurityException)
            {
                entries = new List<CitectLibraryDirectoryEntry>();
                error = ex.Message;
                return false;
            }
        }

        /// <summary>True when <paramref name="bytes"/> starts with the <c>09 00 0C 00</c> library header.</summary>
        public static bool HasLibraryHeader(byte[] bytes)
        {
            return IsLibraryHeader(bytes);
        }

        /// <summary>
        /// True when the file at <paramref name="filePath"/> starts with
        /// the <c>09 00 0C 00</c> library header. Unreadable files or
        /// files shorter than the magic return false.
        /// </summary>
        public static bool HasLibraryHeader(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return false;
            }

            try
            {
                using (FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] header = new byte[4];
                    return ReadExactly(stream, header, header.Length) == header.Length && IsLibraryHeader(header);
                }
            }
            catch (Exception ex) when (ex is IOException
                || ex is UnauthorizedAccessException
                || ex is ArgumentException
                || ex is NotSupportedException
                || ex is System.Security.SecurityException)
            {
                return false;
            }
        }

        private static bool IsLibraryHeader(byte[] header)
        {
            return header != null
                && header.Length >= 4
                && header[0] == 0x09
                && header[1] == 0x00
                && header[2] == 0x0C
                && header[3] == 0x00;
        }

        private static CitectLibraryDirectoryEntry ParseRecord(byte[] buffer, int offset, int slotIndex)
        {
            // Live-entry rule (Spike B): flags byte 0 == 1 and a
            // non-empty name. Byte 1 is ignored by design.
            if (buffer[offset] != 1)
            {
                return null;
            }

            int nameLength = 0;
            while (nameLength < NameLength && buffer[offset + NameOffset + nameLength] != 0)
            {
                nameLength++;
            }

            string name = Cp1252.GetString(buffer, offset + NameOffset, nameLength).Trim();
            if (name.Length == 0)
            {
                return null;
            }

            return new CitectLibraryDirectoryEntry
            {
                Name = name,
                Flags = BitConverter.ToUInt16(buffer, offset),
                Index = slotIndex,
                BodyOffset = BitConverter.ToUInt32(buffer, offset + BodyOffsetOffset),
                BodySize = BitConverter.ToUInt32(buffer, offset + BodySizeOffset)
            };
        }

        private static int ReadExactly(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = stream.Read(buffer, total, count - total);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }
    }
}
