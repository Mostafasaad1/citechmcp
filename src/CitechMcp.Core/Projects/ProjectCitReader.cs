using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CitechMcp.Core.Dbf;

namespace CitechMcp.Core.Projects
{
    /// <summary>Thrown when a PROJECT.CIT file is not a readable compound file or has no usable `Name` stream.</summary>
    public sealed class ProjectCitFormatException : Exception
    {
        public ProjectCitFormatException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Minimal OLE compound-file (CFB) reader/stamper for a project's
    /// `PROJECT.CIT` internal name (ticket #17 Phase H). Verified on
    /// real samples (Tab starter clone, qq, Example, System, SA_Library;
    /// both 512-byte-sector v3 and 4096-byte-sector v4 files): the
    /// file is a flat CFB of small named streams, and the internal
    /// project name that Graphics Builder reports via
    /// `ProjectSelected` is the exact byte content of the `Name`
    /// stream (no terminator; mini-stream when below the 4096 cutoff).
    /// A starter clone keeps the starter's built-in internal name
    /// (e.g. `Tab_Style_1_HD1080_titlebar`) regardless of the folder /
    /// registry name it is cloned to, so `create_project` stamps the
    /// `Name` stream to the new project name after extraction (in
    /// place, byte-length preserving for every other byte; the stream
    /// directory entry's size field is updated), and the Graphics
    /// Builder bridge tolerates pre-existing clones whose internal
    /// name differs from the registry name.
    /// </summary>
    public static class ProjectCitReader
    {
        public const string ProjectCitFileName = "PROJECT.CIT";
        public const string NameStreamName = "Name";

        private static readonly byte[] CfbMagic = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
        private const uint EndOfChain = 0xFFFFFFFE;
        private const uint FreeSector = 0xFFFFFFFF;
        private const uint FatSectorMarker = 0xFFFFFFFD;
        private const uint DifAtSectorMarker = 0xFFFFFFFC;

        /// <summary>
        /// Internal project name from `<paramref name="projectDirectory"/>/PROJECT.CIT`
        /// (file matched case-insensitively), or null when the file or
        /// `Name` stream is missing/unreadable. Never throws.
        /// </summary>
        public static string TryReadInternalName(string projectDirectory)
        {
            try
            {
                string path = FindProjectCit(projectDirectory);
                if (path == null)
                {
                    return null;
                }

                return ReadInternalName(File.ReadAllBytes(path));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Internal project name from raw PROJECT.CIT bytes. Throws <see cref="ProjectCitFormatException"/> on structural problems.</summary>
        public static string ReadInternalName(byte[] citBytes)
        {
            CfbFile file = CfbFile.Parse(citBytes);
            StreamInfo stream = file.FindNameStream();
            byte[] content = file.ReadStream(stream);
            return DbfTableFile.TextEncoding.GetString(content).TrimEnd('\0', ' ').Trim();
        }

        /// <summary>
        /// Returns a copy of <paramref name="citBytes"/> with the `Name`
        /// stream content replaced by <paramref name="newName"/> (ANSI
        /// single-byte). Only the name bytes (within the stream's
        /// already-allocated mini/regular sectors) and the stream
        /// directory entry's size field change; every other byte —
        /// including the rest of the allocated sector space beyond
        /// the old content — is preserved (the old content region is
        /// zero-filled past the new name). The stamped bytes are
        /// read-back verified before returning.
        /// </summary>
        public static byte[] StampInternalName(byte[] citBytes, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName))
            {
                throw new ArgumentException("A project name is required to stamp PROJECT.CIT.", "newName");
            }

            byte[] nameBytes;
            try
            {
                nameBytes = StrictAnsiEncoding.GetBytes(newName);
            }
            catch (EncoderFallbackException ex)
            {
                throw new ProjectCitFormatException(
                    "Project name '" + newName + "' cannot be encoded in single-byte ANSI for PROJECT.CIT: " + ex.Message);
            }

            if (nameBytes.Length == 0 || nameBytes.Length != newName.Length)
            {
                throw new ProjectCitFormatException(
                    "Project name '" + newName + "' does not encode to single-byte ANSI for PROJECT.CIT.");
            }

            CfbFile file = CfbFile.Parse(citBytes);
            StreamInfo stream = file.FindNameStream();
            long capacity = file.StreamCapacity(stream);
            if (nameBytes.Length > capacity)
            {
                throw new ProjectCitFormatException(
                    "Project name '" + newName + "' (" + nameBytes.Length + " bytes) exceeds the PROJECT.CIT "
                    + "Name stream capacity (" + capacity + " bytes).");
            }

            byte[] stamped = (byte[])citBytes.Clone();
            List<FileSegment> segments = file.StreamFileSegments(stream);

            // Zero-fill the old content region first (up to the capacity
            // actually allocated, bounded by the old stream size), then
            // write the new name at logical offset 0.
            long zeroUntil = Math.Min(stream.Size, capacity);
            WriteLogical(stamped, segments, new byte[0], 0, zeroUntil);
            WriteLogical(stamped, segments, nameBytes, 0, nameBytes.Length);

            // Directory entry stream size (uint64 at entry offset + 120).
            byte[] sizeBytes = BitConverter.GetBytes((ulong)nameBytes.Length);
            Array.Copy(sizeBytes, 0, stamped, stream.EntryOffset + 120, sizeBytes.Length);

            string verified = ReadInternalName(stamped);
            if (!string.Equals(verified, newName, StringComparison.Ordinal))
            {
                throw new ProjectCitFormatException(
                    "PROJECT.CIT stamp read-back mismatch: expected '" + newName + "', read '" + verified + "'.");
            }

            return stamped;
        }

        /// <summary>Locate PROJECT.CIT (case-insensitive) in a project directory, or null.</summary>
        public static string FindProjectCit(string projectDirectory)
        {
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return null;
            }

            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetFileName(file), ProjectCitFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        private static readonly Encoding StrictAnsiEncoding = Encoding.GetEncoding(
            1252, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);

        private static void WriteLogical(byte[] target, List<FileSegment> segments, byte[] data, long logicalStart, long length)
        {
            long written = 0;
            long logical = 0;
            foreach (FileSegment segment in segments)
            {
                long segmentLogicalStart = logical;
                long segmentLogicalEnd = logical + segment.Count;
                logical = segmentLogicalEnd;
                if (segmentLogicalEnd <= logicalStart)
                {
                    continue;
                }

                long from = Math.Max(logicalStart, segmentLogicalStart);
                long to = Math.Min(logicalStart + length, segmentLogicalEnd);
                if (to <= from)
                {
                    continue;
                }

                int fileOffset = segment.FileOffset + (int)(from - segmentLogicalStart);
                int count = (int)(to - from);
                if (data.Length == 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        target[fileOffset + i] = 0;
                    }
                }
                else
                {
                    Array.Copy(data, (int)(from - logicalStart), target, fileOffset, count);
                }

                written += count;
                if (written >= length)
                {
                    break;
                }
            }
        }

        private sealed class FileSegment
        {
            public int FileOffset;
            public int Count;
        }

        private sealed class StreamInfo
        {
            public string Name;
            public int EntryOffset;
            public uint FirstSector;
            public long Size;
        }

        /// <summary>
        /// Minimal read/write view over a compound file: header, FAT
        /// (incl. DIFAT chain), directory chain, miniFAT + mini
        /// container. Supports both 512- and 4096-byte sector files.
        /// Enough to locate the `Name` stream, read it, and map its
        /// logical bytes to file offsets for in-place stamping.
        /// </summary>
        private sealed class CfbFile
        {
            private byte[] _bytes;
            private int _sectorSize;
            private int _miniSectorSize;
            private uint _miniCutoff;
            private List<uint> _fat;
            private List<uint> _miniFat;
            private List<uint> _directorySectors;
            private List<StreamInfo> _streams;
            private StreamInfo _rootEntry;

            private CfbFile()
            {
            }

            public static CfbFile Parse(byte[] bytes)
            {
                if (bytes == null || bytes.Length < 512)
                {
                    throw new ProjectCitFormatException("PROJECT.CIT is too short to be a compound file.");
                }

                for (int i = 0; i < CfbMagic.Length; i++)
                {
                    if (bytes[i] != CfbMagic[i])
                    {
                        throw new ProjectCitFormatException("PROJECT.CIT does not start with the compound-file signature.");
                    }
                }

                var file = new CfbFile();
                file._bytes = bytes;
                int sectorShift = BitConverter.ToUInt16(bytes, 30);
                int miniShift = BitConverter.ToUInt16(bytes, 32);
                if (sectorShift != 9 && sectorShift != 12)
                {
                    throw new ProjectCitFormatException(
                        "Unsupported compound-file sector shift " + sectorShift + ".");
                }

                file._sectorSize = 1 << sectorShift;
                file._miniSectorSize = 1 << miniShift;
                file._miniCutoff = BitConverter.ToUInt32(bytes, 56);
                uint firstDirSector = BitConverter.ToUInt32(bytes, 48);
                uint firstMiniFatSector = BitConverter.ToUInt32(bytes, 60);
                uint firstDifatSector = BitConverter.ToUInt32(bytes, 68);
                uint numFatSectors = BitConverter.ToUInt32(bytes, 44);
                uint numDifatSectors = BitConverter.ToUInt32(bytes, 72);

                // DIFAT: header array (109) + DIFAT chain sectors.
                var fatSectorIds = new List<uint>();
                for (int i = 0; i < 109; i++)
                {
                    uint id = BitConverter.ToUInt32(bytes, 76 + i * 4);
                    if (id < 0xFFFFFFFA)
                    {
                        fatSectorIds.Add(id);
                    }
                }

                uint difat = firstDifatSector;
                int difatGuard = 0;
                while (difat < 0xFFFFFFFA && difatGuard++ < 1024)
                {
                    int offset = file.SectorOffset(difat);
                    int entriesPerSector = file._sectorSize / 4 - 1;
                    for (int i = 0; i < entriesPerSector; i++)
                    {
                        uint id = BitConverter.ToUInt32(bytes, offset + i * 4);
                        if (id < 0xFFFFFFFA)
                        {
                            fatSectorIds.Add(id);
                        }
                    }

                    difat = BitConverter.ToUInt32(bytes, offset + file._sectorSize - 4);
                }

                if (numFatSectors > 0 && fatSectorIds.Count < numFatSectors)
                {
                    // Tolerate: use every FAT sector the DIFAT actually lists.
                }

                file._fat = new List<uint>();
                foreach (uint fatSector in fatSectorIds)
                {
                    int offset = file.SectorOffset(fatSector);
                    for (int i = 0; i < file._sectorSize / 4; i++)
                    {
                        file._fat.Add(BitConverter.ToUInt32(bytes, offset + i * 4));
                    }
                }

                if (firstMiniFatSector < 0xFFFFFFFA)
                {
                    file._miniFat = new List<uint>();
                    foreach (uint sector in file.Chain(firstMiniFatSector, file._fat))
                    {
                        int offset = file.SectorOffset(sector);
                        for (int i = 0; i < file._sectorSize / 4; i++)
                        {
                            file._miniFat.Add(BitConverter.ToUInt32(bytes, offset + i * 4));
                        }
                    }
                }
                else
                {
                    file._miniFat = new List<uint>();
                }

                file._directorySectors = file.Chain(firstDirSector, file._fat);
                if (file._directorySectors.Count == 0)
                {
                    throw new ProjectCitFormatException("PROJECT.CIT has no directory chain.");
                }

                file._streams = new List<StreamInfo>();
                int entriesPerDirSector = file._sectorSize / 128;
                for (int sectorIndex = 0; sectorIndex < file._directorySectors.Count; sectorIndex++)
                {
                    int sectorOffset = file.SectorOffset(file._directorySectors[sectorIndex]);
                    for (int entryIndex = 0; entryIndex < entriesPerDirSector; entryIndex++)
                    {
                        int entryOffset = sectorOffset + entryIndex * 128;
                        if (entryOffset + 128 > bytes.Length)
                        {
                            throw new ProjectCitFormatException("PROJECT.CIT directory entry runs past end of file.");
                        }

                        byte entryType = bytes[entryOffset + 66];
                        if (entryType == 0)
                        {
                            continue;
                        }

                        int nameLength = BitConverter.ToUInt16(bytes, entryOffset + 64);
                        string name = string.Empty;
                        if (nameLength >= 2 && nameLength <= 64)
                        {
                            name = Encoding.Unicode.GetString(bytes, entryOffset, nameLength - 2);
                        }

                        var info = new StreamInfo
                        {
                            Name = name,
                            EntryOffset = entryOffset,
                            FirstSector = BitConverter.ToUInt32(bytes, entryOffset + 116),
                            Size = (long)BitConverter.ToUInt64(bytes, entryOffset + 120)
                        };
                        if (entryType == 5 && file._rootEntry == null)
                        {
                            file._rootEntry = info;
                        }
                        else if (entryType == 2)
                        {
                            file._streams.Add(info);
                        }
                    }
                }

                if (file._rootEntry == null)
                {
                    throw new ProjectCitFormatException("PROJECT.CIT has no root entry.");
                }

                return file;
            }

            private int SectorOffset(uint sector)
            {
                long offset = ((long)sector + 1) * _sectorSize;
                if (offset < 0 || offset > _bytes.Length)
                {
                    throw new ProjectCitFormatException("Compound-file sector " + sector + " is outside the file.");
                }

                return (int)offset;
            }

            private List<uint> Chain(uint start, List<uint> table)
            {
                var result = new List<uint>();
                uint current = start;
                int guard = 0;
                int maxSteps = table.Count + 2;
                while (current < 0xFFFFFFFA && guard++ <= maxSteps)
                {
                    if (current >= table.Count)
                    {
                        throw new ProjectCitFormatException("Compound-file chain walks outside the FAT (sector " + current + ").");
                    }

                    result.Add(current);
                    current = table[(int)current];
                }

                return result;
            }

            public StreamInfo FindNameStream()
            {
                foreach (StreamInfo stream in _streams)
                {
                    if (string.Equals(stream.Name, NameStreamName, StringComparison.OrdinalIgnoreCase))
                    {
                        return stream;
                    }
                }

                throw new ProjectCitFormatException("PROJECT.CIT has no 'Name' stream.");
            }

            public byte[] ReadStream(StreamInfo stream)
            {
                List<FileSegment> segments = StreamFileSegments(stream);
                var content = new byte[stream.Size <= int.MaxValue ? (int)stream.Size : int.MaxValue];
                int written = 0;
                foreach (FileSegment segment in segments)
                {
                    int count = Math.Min(segment.Count, content.Length - written);
                    if (count <= 0)
                    {
                        break;
                    }

                    Array.Copy(_bytes, segment.FileOffset, content, written, count);
                    written += count;
                }

                if (written < content.Length)
                {
                    throw new ProjectCitFormatException("PROJECT.CIT stream '" + stream.Name + "' is truncated.");
                }

                return content;
            }

            public long StreamCapacity(StreamInfo stream)
            {
                long capacity = 0;
                foreach (FileSegment segment in StreamFileSegments(stream))
                {
                    capacity += segment.Count;
                }

                return capacity;
            }

            /// <summary>Ordered file segments holding the stream's logical bytes (mini streams mapped through the root container).</summary>
            public List<FileSegment> StreamFileSegments(StreamInfo stream)
            {
                // The root entry's mini container is itself stored in
                // regular sectors (never as a mini stream).
                bool isMini = !object.ReferenceEquals(stream, _rootEntry) && stream.Size < _miniCutoff;
                var segments = new List<FileSegment>();
                if (!isMini)
                {
                    foreach (uint sector in Chain(stream.FirstSector, _fat))
                    {
                        segments.Add(new FileSegment { FileOffset = SectorOffset(sector), Count = _sectorSize });
                    }

                    return segments;
                }

                // Mini stream: logical ranges inside the root mini container.
                List<FileSegment> containerSegments = StreamFileSegments(_rootEntry);
                List<uint> miniChain = Chain(stream.FirstSector, _miniFat);
                foreach (uint miniSector in miniChain)
                {
                    long containerOffset = (long)miniSector * _miniSectorSize;

                    // Map [containerOffset, containerOffset+_miniSectorSize) through container segments.
                    long consumedBefore = 0;
                    foreach (FileSegment containerSegment in containerSegments)
                    {
                        long segStart = consumedBefore;
                        long segEnd = consumedBefore + containerSegment.Count;
                        consumedBefore = segEnd;
                        long from = Math.Max(segStart, containerOffset);
                        long to = Math.Min(segEnd, containerOffset + _miniSectorSize);
                        if (to > from)
                        {
                            segments.Add(new FileSegment
                            {
                                FileOffset = containerSegment.FileOffset + (int)(from - segStart),
                                Count = (int)(to - from)
                            });
                        }
                    }
                }

                return segments;
            }
        }
    }
}
