using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CitechMcp.Core.Graphics;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Synthetic-buffer builders for the Spike-B decoded Citect
    /// <c>.ctt</c>/<c>.ctl</c>/<c>.ctm</c> directory format (ADR-0019
    /// addendum): 16-byte header (<c>09 00 0C 00</c>, 8 timestamp bytes,
    /// u32 capacity at offset 12) followed by 42-byte records
    /// (<c>[u16 flags][name x32 CP1252][u32 body_off][u32 body_size]</c>).
    /// Shared with <see cref="SearchGraphicsLibraryToolTests"/>.
    /// </summary>
    internal static class SyntheticCitectLibrary
    {
        public sealed class RecordSpec
        {
            public string Name;
            public byte FlagByte0;
            public byte FlagByte1;
            public uint BodyOffset;
            public uint BodySize;
            public byte[] RawNameBytes;
        }

        public static RecordSpec Live(string name)
        {
            return new RecordSpec { Name = name, FlagByte0 = 1, FlagByte1 = 0, BodyOffset = 100, BodySize = 10 };
        }

        public static RecordSpec Live(string name, uint bodyOffset, uint bodySize)
        {
            return new RecordSpec { Name = name, FlagByte0 = 1, FlagByte1 = 0, BodyOffset = bodyOffset, BodySize = bodySize };
        }

        public static RecordSpec Dead(string name)
        {
            return new RecordSpec { Name = name, FlagByte0 = 0, FlagByte1 = 0, BodyOffset = 100, BodySize = 10 };
        }

        public static byte[] MakeRecord(RecordSpec spec)
        {
            byte[] record = new byte[42];
            record[0] = spec.FlagByte0;
            record[1] = spec.FlagByte1;
            byte[] nameBytes = spec.RawNameBytes ?? Encoding.GetEncoding(1252).GetBytes(spec.Name ?? string.Empty);
            Array.Copy(nameBytes, 0, record, 2, Math.Min(nameBytes.Length, 32));
            Array.Copy(BitConverter.GetBytes(spec.BodyOffset), 0, record, 34, 4);
            Array.Copy(BitConverter.GetBytes(spec.BodySize), 0, record, 38, 4);
            return record;
        }

        public static byte[] BuildLibraryBytes(int capacityOverride, params RecordSpec[] records)
        {
            return BuildLibraryBytesInternal(capacityOverride >= 0 ? (uint)capacityOverride : (uint)records.Length, records);
        }

        public static byte[] BuildLibraryBytes(params RecordSpec[] records)
        {
            return BuildLibraryBytesInternal((uint)records.Length, records);
        }

        public static byte[] BuildLibraryBytes(params string[] liveNames)
        {
            var records = new List<RecordSpec>();
            foreach (string name in liveNames)
            {
                records.Add(Live(name));
            }

            return BuildLibraryBytes(records.ToArray());
        }

        private static byte[] BuildLibraryBytesInternal(uint capacity, RecordSpec[] records)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[16];
                header[0] = 0x09;
                header[1] = 0x00;
                header[2] = 0x0C;
                header[3] = 0x00;
                Array.Copy(BitConverter.GetBytes(capacity), 0, header, 12, 4);
                stream.Write(header, 0, header.Length);
                foreach (RecordSpec record in records)
                {
                    byte[] raw = MakeRecord(record);
                    stream.Write(raw, 0, raw.Length);
                }

                // Opaque body bytes follow the directory; not part of the catalog.
                stream.Write(new byte[] { 0xEE, 0xEE, 0xEE }, 0, 3);
                return stream.ToArray();
            }
        }
    }

    /// <summary>
    /// Offline unit tests for <see cref="CitectLibraryDirectoryReader"/>:
    /// valid live records, deleted/empty slots, CP1252 name decoding and
    /// trimming, and truncated/corrupt guards that must never throw.
    /// </summary>
    public sealed class CitectLibraryDirectoryReaderTests
    {
        [Fact]
        public void ParsesLiveRecordsWithBodyFieldsAndSlotIndex()
        {
            byte[] bytes = SyntheticCitectLibrary.BuildLibraryBytes(
                SyntheticCitectLibrary.Live("Valve_1", 1042, 777),
                SyntheticCitectLibrary.Live("Motor_2", 2000, 55));

            // Byte 1 of the flags carries one '1' per file (semantics
            // unproven, ignored): marking it must not change liveness.
            bytes[16 + 1] = 1;

            List<CitectLibraryDirectoryEntry> entries = CitectLibraryDirectoryReader.ParseDirectoryEntries(bytes);

            Assert.Equal(2, entries.Count);
            Assert.Equal("Valve_1", entries[0].Name);
            Assert.Equal(0, entries[0].Index);
            Assert.Equal(1042, entries[0].BodyOffset);
            Assert.Equal(777, entries[0].BodySize);
            Assert.Equal("Motor_2", entries[1].Name);
            Assert.Equal(1, entries[1].Index);
            Assert.Equal(2000, entries[1].BodyOffset);
            Assert.Equal(55, entries[1].BodySize);
        }

        [Fact]
        public void SkipsDeletedAndEmptySlots()
        {
            byte[] bytes = SyntheticCitectLibrary.BuildLibraryBytes(
                SyntheticCitectLibrary.Live("LiveOne"),
                SyntheticCitectLibrary.Dead("DeadOne"),
                SyntheticCitectLibrary.Live(string.Empty),
                new SyntheticCitectLibrary.RecordSpec { Name = string.Empty, FlagByte0 = 0, FlagByte1 = 0 });

            List<CitectLibraryDirectoryEntry> entries = CitectLibraryDirectoryReader.ParseDirectoryEntries(bytes);

            CitectLibraryDirectoryEntry only = Assert.Single(entries);
            Assert.Equal("LiveOne", only.Name);
        }

        [Fact]
        public void DecodesCp1252NamesAndTrimsPadding()
        {
            // "Café" in CP1252 is 43 61 66 E9; trailing spaces before the
            // NUL padding are part of the synthetic buffer and trimmed.
            var spec = new SyntheticCitectLibrary.RecordSpec
            {
                FlagByte0 = 1,
                FlagByte1 = 0,
                RawNameBytes = new byte[] { (byte)'C', (byte)'a', (byte)'f', 0xE9, (byte)' ', (byte)' ' }
            };
            byte[] bytes = SyntheticCitectLibrary.BuildLibraryBytes(spec);

            List<CitectLibraryDirectoryEntry> entries = CitectLibraryDirectoryReader.ParseDirectoryEntries(bytes);

            CitectLibraryDirectoryEntry only = Assert.Single(entries);
            Assert.Equal("Café", only.Name);
        }

        [Fact]
        public void ReadsOnlyToFirstNulInNameField()
        {
            // Junk after the first NUL (never a valid name continuation)
            // must be ignored.
            byte[] nameBytes = new byte[32];
            byte[] prefix = Encoding.ASCII.GetBytes("Tank_1");
            Array.Copy(prefix, 0, nameBytes, 0, prefix.Length);
            nameBytes[7] = (byte)'X';
            var spec = new SyntheticCitectLibrary.RecordSpec { FlagByte0 = 1, RawNameBytes = nameBytes };
            byte[] bytes = SyntheticCitectLibrary.BuildLibraryBytes(spec);

            List<CitectLibraryDirectoryEntry> entries = CitectLibraryDirectoryReader.ParseDirectoryEntries(bytes);

            Assert.Equal("Tank_1", Assert.Single(entries).Name);
        }

        [Fact]
        public void TruncatedAndCorruptBuffersReturnLivePrefixWithoutThrowing()
        {
            Assert.Empty(CitectLibraryDirectoryReader.ParseDirectoryEntries(null));
            Assert.Empty(CitectLibraryDirectoryReader.ParseDirectoryEntries(new byte[0]));
            Assert.Empty(CitectLibraryDirectoryReader.ParseDirectoryEntries(new byte[] { 0x09, 0x00 }));

            // Wrong header magic: not a Citect library container.
            byte[] badMagic = SyntheticCitectLibrary.BuildLibraryBytes(SyntheticCitectLibrary.Live("Valve_1"));
            badMagic[0] = 0x00;
            badMagic[2] = 0x00;
            Assert.Empty(CitectLibraryDirectoryReader.ParseDirectoryEntries(badMagic));

            // Capacity claims 4 slots but only one full record plus a
            // partial second record are present: only the live prefix wins.
            byte[] full = SyntheticCitectLibrary.BuildLibraryBytes(
                SyntheticCitectLibrary.Live("First"),
                SyntheticCitectLibrary.Live("Second"));
            byte[] truncated = new byte[16 + 42 + 10];
            Array.Copy(full, truncated, truncated.Length);
            Array.Copy(BitConverter.GetBytes(4u), 0, truncated, 12, 4);

            List<CitectLibraryDirectoryEntry> entries = CitectLibraryDirectoryReader.ParseDirectoryEntries(truncated);
            Assert.Equal("First", Assert.Single(entries).Name);

            // Absurd capacity with a short buffer must not allocate or throw.
            byte[] hugeCapacity = SyntheticCitectLibrary.BuildLibraryBytes(
                SyntheticCitectLibrary.Live("Only"));
            Array.Copy(BitConverter.GetBytes(uint.MaxValue), 0, hugeCapacity, 12, 4);
            entries = CitectLibraryDirectoryReader.ParseDirectoryEntries(hugeCapacity);
            Assert.Equal("Only", Assert.Single(entries).Name);
        }

        [Fact]
        public void RealCapturedStandardCttParsesToZeroLiveEntries()
        {
            // The captured 352-byte empty Standard style (capacity 8,
            // all slots empty) is a real .ctt container: parsing its
            // directory must succeed (yielding no live entries), never
            // throw, and agree between the file and buffer lanes.
            string path = LocateRealFixture("Standard.ctt");
            Assert.True(File.Exists(path), "real fixture not found: " + path);
            Assert.Equal(352, new FileInfo(path).Length);

            Assert.Empty(CitectLibraryDirectoryReader.ReadDirectoryEntries(path));
            Assert.Empty(CitectLibraryDirectoryReader.ParseDirectoryEntries(File.ReadAllBytes(path)));
        }

        private static string LocateRealFixture(string fileName)
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = Path.Combine(directory, "tests", "CitechMcp.Tests", "Fixtures", "minimal-project", fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                if (File.Exists(Path.Combine(directory, "CitechMcp.sln")))
                {
                    throw new Xunit.Sdk.XunitException("Fixture directory not found under solution root: " + candidate);
                }

                DirectoryInfo parent = Directory.GetParent(directory);
                directory = parent != null ? parent.FullName : null;
            }

            throw new Xunit.Sdk.XunitException("Could not locate the minimal-project fixture directory.");
        }

        [Fact]
        public void ReadsDirectoryFromFileAndStreamAndToleratesMissingFile()
        {
            string directory = Path.Combine(Path.GetTempPath(), "CitechMcpReaderTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                byte[] bytes = SyntheticCitectLibrary.BuildLibraryBytes(
                    SyntheticCitectLibrary.Live("FromFile"),
                    SyntheticCitectLibrary.Dead("Gone"));
                string path = Path.Combine(directory, "valves.ctl");
                File.WriteAllBytes(path, bytes);

                List<CitectLibraryDirectoryEntry> fromFile = CitectLibraryDirectoryReader.ReadDirectoryEntries(path);
                Assert.Equal("FromFile", Assert.Single(fromFile).Name);

                using (FileStream stream = File.OpenRead(path))
                {
                    List<CitectLibraryDirectoryEntry> fromStream = CitectLibraryDirectoryReader.ReadDirectoryEntries(stream);
                    Assert.Equal("FromFile", Assert.Single(fromStream).Name);
                }

                Assert.Empty(CitectLibraryDirectoryReader.ReadDirectoryEntries(Path.Combine(directory, "missing.ctl")));
            }
            finally
            {
                try { Directory.Delete(directory, true); }
                catch { /* best-effort cleanup */ }
            }
        }

        [Fact]
        public void ReadsCtlFileHeldOpenWithReadWriteShareSucceedsCleanly()
        {
            // Medium #1 regression: a .ctl held open ReadWrite with
            // FileShare.ReadWrite (concurrent Graphics Builder/Studio)
            // must read cleanly — no sharing violation, no error.
            string directory = Path.Combine(Path.GetTempPath(), "CitechMcpReaderLockTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                byte[] bytes = SyntheticCitectLibrary.BuildLibraryBytes(
                    SyntheticCitectLibrary.Live("Valve_1"),
                    SyntheticCitectLibrary.Live("Valve_2"));
                string path = Path.Combine(directory, "valves.ctl");
                File.WriteAllBytes(path, bytes);

                using (FileStream held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    IReadOnlyList<CitectLibraryDirectoryEntry> entries;
                    string error;
                    bool ok = CitectLibraryDirectoryReader.TryReadDirectoryEntries(path, out entries, out error);

                    Assert.True(ok, error);
                    Assert.Null(error);
                    Assert.Equal(2, entries.Count);
                    Assert.Equal("Valve_1", entries[0].Name);
                    Assert.Equal("Valve_2", entries[1].Name);

                    List<CitectLibraryDirectoryEntry> viaList = CitectLibraryDirectoryReader.ReadDirectoryEntries(path);
                    Assert.Equal(2, viaList.Count);
                }
            }
            finally
            {
                try { Directory.Delete(directory, true); }
                catch { /* best-effort cleanup */ }
            }
        }

        [Fact]
        public void TryReadReportsFailureForExclusivelyLockedFile()
        {
            string directory = Path.Combine(Path.GetTempPath(), "CitechMcpReaderLockTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "valves.ctl");
                File.WriteAllBytes(path, SyntheticCitectLibrary.BuildLibraryBytes("Valve_1"));

                using (FileStream held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    IReadOnlyList<CitectLibraryDirectoryEntry> entries;
                    string error;
                    bool ok = CitectLibraryDirectoryReader.TryReadDirectoryEntries(path, out entries, out error);

                    Assert.False(ok);
                    Assert.False(string.IsNullOrEmpty(error));
                    Assert.Empty(entries);
                }
            }
            finally
            {
                try { Directory.Delete(directory, true); }
                catch { /* best-effort cleanup */ }
            }
        }
    }
}
