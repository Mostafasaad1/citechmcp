namespace CitechMcp.Core.Dbf
{
    /// <summary>
    /// One field descriptor from a dBASE III table header: name, single-letter
    /// type code, byte width, and decimal count, plus the byte offset of the
    /// field within a record (excluding the 1-byte deletion flag at offset 0).
    /// Widths are byte widths in the file's ANSI encoding, exactly as stored
    /// in the header.
    /// </summary>
    public sealed class DbfFieldDefinition
    {
        public DbfFieldDefinition(string name, char fieldType, int width, int decimalCount, int offset)
        {
            Name = name;
            FieldType = fieldType;
            Width = width;
            DecimalCount = decimalCount;
            Offset = offset;
        }

        public string Name { get; }

        /// <summary>dBASE type code: C, N, F, L, D, I, T, Y, M, ...</summary>
        public char FieldType { get; }

        /// <summary>Field width in bytes as stored in the header.</summary>
        public int Width { get; }

        public int DecimalCount { get; }

        /// <summary>Byte offset of this field's first byte within a record.</summary>
        public int Offset { get; }
    }
}
