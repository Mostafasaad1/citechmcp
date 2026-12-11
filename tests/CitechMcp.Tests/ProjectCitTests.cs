using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Projects;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Builds minimal v3 (512-byte sector) compound files with flat
    /// mini streams — the shape of real PROJECT.CIT files (verified
    /// against Tab starter / qq / System / SA_Library samples: stream
    /// `Name` carries the internal project name as exact-length bytes).
    /// Layout: header(512) | FAT(512) | Directory(512) | MiniFAT(512) |
    /// mini-container sectors. Directory entry i (0=root) at file
    /// offset 512+512 + i*128; mini container starts at sector 3.
    /// </summary>
    internal static class TestCfbBuilder
    {
        public const int SectorSize = 512;
        public const int MiniSectorSize = 64;
        public const uint EndOfChain = 0xFFFFFFFE;
        public const uint FreeSector = 0xFFFFFFFF;
        public const uint FatSectorMarker = 0xFFFFFFFD;

        /// <summary>File offset where the mini container (root stream) starts in files built here.</summary>
        public const int MiniContainerFileOffset = 512 + 3 * SectorSize;

        /// <summary>File offset of directory entry <paramref name="index"/>'s size field (entry offset + 120).</summary>
        public static int DirectoryEntrySizeOffset(int index)
        {
            return 512 + SectorSize + index * 128 + 120;
        }

        public static byte[] BuildCfb(params Tuple<string, byte[]>[] streams)
        {
            // Allocate mini sectors per stream, in order.
            var miniFat = new List<uint>();
            var container = new List<byte>();
            var firstMiniSectors = new List<uint>();
            for (int s = 0; s < streams.Length; s++)
            {
                byte[] content = streams[s].Item2 ?? new byte[0];
                uint first = (uint)miniFat.Count;
                firstMiniSectors.Add(first);
                int miniCount = Math.Max(0, (content.Length + MiniSectorSize - 1) / MiniSectorSize);
                for (int m = 0; m < miniCount; m++)
                {
                    uint sectorIndex = first + (uint)m;
                    miniFat.Add(m == miniCount - 1 ? EndOfChain : sectorIndex + 1);
                    var miniSector = new byte[MiniSectorSize];
                    int copy = Math.Min(MiniSectorSize, Math.Max(0, content.Length - m * MiniSectorSize));
                    if (copy > 0)
                    {
                        Array.Copy(content, m * MiniSectorSize, miniSector, 0, copy);
                    }

                    container.AddRange(miniSector);
                }
            }

            int containerSectors = Math.Max(1, (container.Count + SectorSize - 1) / SectorSize);
            int totalSectors = 3 + containerSectors;
            byte[] fileBytes = new byte[512 + totalSectors * SectorSize];

            // Header.
            byte[] magic = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            Array.Copy(magic, fileBytes, magic.Length);
            BitConverter.GetBytes((ushort)0x003E).CopyTo(fileBytes, 24); // minor
            BitConverter.GetBytes((ushort)0x0003).CopyTo(fileBytes, 26); // major v3
            BitConverter.GetBytes((ushort)0xFFFE).CopyTo(fileBytes, 28); // byte order
            BitConverter.GetBytes((ushort)9).CopyTo(fileBytes, 30);      // sector shift 512
            BitConverter.GetBytes((ushort)6).CopyTo(fileBytes, 32);      // mini sector shift 64
            BitConverter.GetBytes(0u).CopyTo(fileBytes, 40);             // num dir sectors (v3: 0)
            BitConverter.GetBytes(1u).CopyTo(fileBytes, 44);             // num FAT sectors
            BitConverter.GetBytes(1u).CopyTo(fileBytes, 48);             // first dir sector
            BitConverter.GetBytes(4096u).CopyTo(fileBytes, 56);          // mini cutoff
            BitConverter.GetBytes(2u).CopyTo(fileBytes, 60);             // first miniFAT sector
            BitConverter.GetBytes(1u).CopyTo(fileBytes, 64);             // num miniFAT sectors
            BitConverter.GetBytes(EndOfChain).CopyTo(fileBytes, 68);     // first DIFAT sector
            BitConverter.GetBytes(0u).CopyTo(fileBytes, 72);             // num DIFAT sectors
            for (int i = 0; i < 109; i++)
            {
                BitConverter.GetBytes(FreeSector).CopyTo(fileBytes, 76 + i * 4);
            }

            BitConverter.GetBytes(0u).CopyTo(fileBytes, 76); // DIFAT[0] = FAT sector 0

            // FAT sector (sector 0 at file offset 512).
            int fatOffset = 512;
            for (int i = 0; i < SectorSize / 4; i++)
            {
                BitConverter.GetBytes(FreeSector).CopyTo(fileBytes, fatOffset + i * 4);
            }

            BitConverter.GetBytes(FatSectorMarker).CopyTo(fileBytes, fatOffset);
            BitConverter.GetBytes(EndOfChain).CopyTo(fileBytes, fatOffset + 4);
            BitConverter.GetBytes(EndOfChain).CopyTo(fileBytes, fatOffset + 8);
            for (int c = 0; c < containerSectors; c++)
            {
                uint next = c == containerSectors - 1 ? EndOfChain : (uint)(4 + c);
                BitConverter.GetBytes(next).CopyTo(fileBytes, fatOffset + (3 + c) * 4);
            }

            // Directory sector (sector 1 at file offset 1024).
            int dirOffset = 512 + SectorSize;
            WriteDirEntry(fileBytes, dirOffset, 0, "Root Entry", 5, 3, (ulong)container.Count);
            for (int s = 0; s < streams.Length; s++)
            {
                byte[] content = streams[s].Item2 ?? new byte[0];
                WriteDirEntry(
                    fileBytes, dirOffset, s + 1, streams[s].Item1, 2,
                    content.Length == 0 ? EndOfChain : firstMiniSectors[s], (ulong)content.Length);
            }

            // MiniFAT sector (sector 2 at file offset 1536).
            int miniFatOffset = 512 + 2 * SectorSize;
            for (int i = 0; i < SectorSize / 4; i++)
            {
                BitConverter.GetBytes(FreeSector).CopyTo(fileBytes, miniFatOffset + i * 4);
            }

            for (int i = 0; i < miniFat.Count; i++)
            {
                BitConverter.GetBytes(miniFat[i]).CopyTo(fileBytes, miniFatOffset + i * 4);
            }

            // Mini container sectors (sector 3..).
            Array.Copy(container.ToArray(), 0, fileBytes, MiniContainerFileOffset, container.Count);
            return fileBytes;
        }

        private static void WriteDirEntry(byte[] fileBytes, int dirOffset, int index, string name, byte type, uint firstSector, ulong size)
        {
            int entryOffset = dirOffset + index * 128;
            byte[] nameBytes = Encoding.Unicode.GetBytes(name + '\0');
            Array.Copy(nameBytes, 0, fileBytes, entryOffset, Math.Min(nameBytes.Length, 64));
            BitConverter.GetBytes((ushort)Math.Min(nameBytes.Length, 64)).CopyTo(fileBytes, entryOffset + 64);
            fileBytes[entryOffset + 66] = type;
            fileBytes[entryOffset + 67] = 1; // black color flag (ignored by readers)
            BitConverter.GetBytes(FreeSector).CopyTo(fileBytes, entryOffset + 68); // left sibling
            BitConverter.GetBytes(FreeSector).CopyTo(fileBytes, entryOffset + 72); // right sibling
            BitConverter.GetBytes(FreeSector).CopyTo(fileBytes, entryOffset + 76); // child
            BitConverter.GetBytes(firstSector).CopyTo(fileBytes, entryOffset + 116);
            BitConverter.GetBytes(size).CopyTo(fileBytes, entryOffset + 120);
        }

        public static byte[] BuildProjectCit(string internalName)
        {
            return BuildCfb(
                Tuple.Create("Name", Encoding.ASCII.GetBytes(internalName)),
                Tuple.Create("Desc", Encoding.ASCII.GetBytes("Test project")),
                Tuple.Create("CompState", Encoding.ASCII.GetBytes("UNCOMPILED")));
        }
    }

    /// <summary>
    /// Ticket #17 Phase H: PROJECT.CIT internal-name reader/stamper
    /// (`ProjectCitReader`) against test-built compound files shaped
    /// like the verified real samples. Stamp exactness: only the
    /// Name stream bytes and its directory-entry size field change.
    /// </summary>
    public sealed class ProjectCitTests
    {
        [Fact]
        public void ReadInternalNameRoundTripsBuiltFile()
        {
            byte[] cit = TestCfbBuilder.BuildProjectCit("Tab_Style_1_HD1080_titlebar");

            Assert.Equal("Tab_Style_1_HD1080_titlebar", ProjectCitReader.ReadInternalName(cit));
        }

        [Fact]
        public void StampShorterNamePreservesAllOtherBytes()
        {
            byte[] cit = TestCfbBuilder.BuildProjectCit("Tab_Style_1_HD1080_titlebar");

            byte[] stamped = ProjectCitReader.StampInternalName(cit, "Live17Proj");

            Assert.Equal("Live17Proj", ProjectCitReader.ReadInternalName(stamped));
            Assert.Equal(cit.Length, stamped.Length);
            var allowed = new HashSet<int>();
            // Name stream mini sector: mini container file region, first 64-byte mini sector.
            for (int i = TestCfbBuilder.MiniContainerFileOffset;
                 i < TestCfbBuilder.MiniContainerFileOffset + TestCfbBuilder.MiniSectorSize; i++)
            {
                allowed.Add(i);
            }

            // Directory entry size field for stream index 1 (Name).
            for (int i = 0; i < 8; i++)
            {
                allowed.Add(TestCfbBuilder.DirectoryEntrySizeOffset(1) + i);
            }

            for (int i = 0; i < cit.Length; i++)
            {
                if (cit[i] != stamped[i])
                {
                    Assert.True(allowed.Contains(i), "Unexpected byte change at offset " + i);
                }
            }

            // Size field updated to the new name length.
            Assert.Equal(
                (ulong)"Live17Proj".Length,
                BitConverter.ToUInt64(stamped, TestCfbBuilder.DirectoryEntrySizeOffset(1)));
        }

        [Fact]
        public void StampLongerNameWithinMiniSectorCapacitySucceeds()
        {
            byte[] cit = TestCfbBuilder.BuildProjectCit("ShortName");
            string longName = new string('A', 40);

            byte[] stamped = ProjectCitReader.StampInternalName(cit, longName);

            Assert.Equal(longName, ProjectCitReader.ReadInternalName(stamped));
        }

        [Fact]
        public void StampNameExceedingSlotCapacityFails()
        {
            byte[] cit = TestCfbBuilder.BuildProjectCit("Tab_Style_1_HD1080_titlebar");
            string tooLong = new string('B', 65); // > 64-byte mini sector capacity

            Assert.Throws<ProjectCitFormatException>(delegate { ProjectCitReader.StampInternalName(cit, tooLong); });
        }

        [Fact]
        public void StampSameNameIsByteIdentical()
        {
            byte[] cit = TestCfbBuilder.BuildProjectCit("Live17Proj");

            byte[] stamped = ProjectCitReader.StampInternalName(cit, "Live17Proj");

            Assert.Equal(cit, stamped);
        }

        [Fact]
        public void MissingNameStreamFailsReadAndStamp()
        {
            byte[] cit = TestCfbBuilder.BuildCfb(
                Tuple.Create("Desc", Encoding.ASCII.GetBytes("no name here")));

            Assert.Throws<ProjectCitFormatException>(delegate { ProjectCitReader.ReadInternalName(cit); });
            Assert.Throws<ProjectCitFormatException>(delegate { ProjectCitReader.StampInternalName(cit, "Live17Proj"); });
        }

        [Fact]
        public void NonCfbBytesFailReadAndStamp()
        {
            byte[] notCfb = Encoding.ASCII.GetBytes(new string('x', 1024));

            Assert.Throws<ProjectCitFormatException>(delegate { ProjectCitReader.ReadInternalName(notCfb); });
            Assert.Throws<ProjectCitFormatException>(delegate { ProjectCitReader.StampInternalName(notCfb, "Live17Proj"); });
        }

        [Fact]
        public void TryReadInternalNameFromDirectoryRoundTripsAndToleratesMissing()
        {
            string directory = Path.Combine(Path.GetTempPath(), "CitechMcpProjectCitTests-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(directory);
                Assert.Null(ProjectCitReader.TryReadInternalName(directory));

                File.WriteAllBytes(
                    Path.Combine(directory, "PROJECT.CIT"),
                    TestCfbBuilder.BuildProjectCit("InternalNameX"));
                Assert.Equal("InternalNameX", ProjectCitReader.TryReadInternalName(directory));
                Assert.Null(ProjectCitReader.TryReadInternalName(Path.Combine(directory, "does-not-exist")));
            }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
            }
        }
    }
}
