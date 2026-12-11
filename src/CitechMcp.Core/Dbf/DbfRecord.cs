using System.Collections.Generic;

namespace CitechMcp.Core.Dbf
{
    /// <summary>
    /// One stored record: its 0-based record index, deletion flag
    /// (dBASE III: 0x20 live, 0x2A logically deleted), the exact raw record
    /// bytes (preserved verbatim for untouched rows), and the decoded field
    /// values in header order.
    /// </summary>
    public sealed class DbfRecord
    {
        public DbfRecord(int index, bool isDeleted, byte[] rawBytes, Dictionary<string, object> values)
        {
            Index = index;
            IsDeleted = isDeleted;
            RawBytes = rawBytes;
            Values = values;
        }

        /// <summary>0-based position of this record in the table file.</summary>
        public int Index { get; }

        public bool IsDeleted { get; set; }

        /// <summary>
        /// Exact record bytes including the deletion-flag byte. Mutating a
        /// single field is done by overwriting that field's byte slice so
        /// untouched fields keep their original bytes.
        /// </summary>
        public byte[] RawBytes { get; set; }

        /// <summary>Decoded values keyed by canonical (header) field name, in header order.</summary>
        public Dictionary<string, object> Values { get; set; }
    }
}
