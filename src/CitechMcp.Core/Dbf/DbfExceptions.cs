using System;

namespace CitechMcp.Core.Dbf
{
    /// <summary>Raised when a file cannot be parsed as a dBASE III table.</summary>
    public sealed class DbfFormatException : Exception
    {
        public DbfFormatException(string message)
            : base(message)
        {
        }
    }

    /// <summary>Kind of a per-field encode failure.</summary>
    public enum DbfFieldEncodeErrorKind
    {
        /// <summary>The ANSI-encoded value is wider than the field width.</summary>
        Overflow,

        /// <summary>The value contains a character with no ANSI (CP1252) mapping.</summary>
        UnmappableCharacter,

        /// <summary>The value type cannot be stored in the field type.</summary>
        TypeMismatch
    }

    /// <summary>
    /// Raised when a single field value cannot be encoded into its field
    /// width/type. Carries field-level detail so callers can map overflow to
    /// <c>field_overflow</c> and every other encode failure to
    /// <c>validation_failed</c>; never silently truncates or transliterates.
    /// </summary>
    public sealed class DbfFieldEncodeException : Exception
    {
        public DbfFieldEncodeException(
            DbfFieldEncodeErrorKind kind,
            string fieldName,
            int width,
            int byteLength,
            object value,
            string message)
            : base(message)
        {
            Kind = kind;
            FieldName = fieldName;
            Width = width;
            ByteLength = byteLength;
            Value = value;
        }

        public DbfFieldEncodeErrorKind Kind { get; }

        public string FieldName { get; }

        public int Width { get; }

        /// <summary>Encoded byte length of the offending value, or -1 when not applicable.</summary>
        public int ByteLength { get; }

        public object Value { get; }
    }
}
