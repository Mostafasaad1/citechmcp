using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CitechMcp.Core.Dbf
{
    /// <summary>
    /// Binary dBASE III table reader/writer.
    ///
    /// Fidelity contract: the header prefix bytes (version/date/reserved bytes,
    /// field descriptors, terminator, and any padding up to the header length)
    /// and every untouched record's bytes round-trip exactly; the only header
    /// bytes rewritten are the record-count field. Some Citect tables ship
    /// without the trailing 0x1A EOF marker (for example computer.DBF and
    /// units.DBF in the Example project); that trait is preserved.
    ///
    /// Text is encoded/decoded in system ANSI (code page 1252, the
    /// Encoding.Default equivalent) with an exception fallback on encode:
    /// unmappable characters fail, they are never transliterated. Widths are
    /// checked on encoded bytes, never on character counts, and overflow is
    /// never silently truncated.
    /// </summary>
    public sealed class DbfTableFile
    {
        public const byte LiveRecordFlag = 0x20;
        public const byte DeletedRecordFlag = 0x2A;
        private const byte HeaderTerminator = 0x0D;
        private const byte EofMarker = 0x1A;
        private const int HeaderFixedLength = 32;
        private const int FieldDescriptorLength = 32;

        private static readonly Encoding AnsiEncoding = CreateAnsiEncoding();

        private readonly byte[] _headerBytes;
        private readonly byte[] _trailerBytes;

        private DbfTableFile(
            List<DbfFieldDefinition> fields,
            List<DbfRecord> records,
            byte[] headerBytes,
            byte[] trailerBytes,
            bool hasEofMarker)
        {
            Fields = fields;
            Records = records;
            _headerBytes = headerBytes;
            _trailerBytes = trailerBytes;
            HasEofMarker = hasEofMarker;
        }

        /// <summary>System-ANSI (CP1252) encoding used for all text fields; encode fails on unmappable characters.</summary>
        public static Encoding TextEncoding
        {
            get { return AnsiEncoding; }
        }

        public IReadOnlyList<DbfFieldDefinition> Fields { get; }

        /// <summary>Live mutable record list (append/update/delete-flag in place, then <see cref="ToBytes"/>).</summary>
        public List<DbfRecord> Records { get; }

        public int HeaderLength
        {
            get { return _headerBytes.Length; }
        }

        public int RecordLength
        {
            get
            {
                int length = 1;
                foreach (DbfFieldDefinition field in Fields)
                {
                    length += field.Width;
                }

                return length;
            }
        }

        /// <summary>True when the source file carried the trailing 0x1A EOF marker.</summary>
        public bool HasEofMarker { get; }

        public DbfFieldDefinition FindField(string fieldName)
        {
            if (fieldName == null)
            {
                return null;
            }

            foreach (DbfFieldDefinition field in Fields)
            {
                if (string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    return field;
                }
            }

            return null;
        }

        public static DbfTableFile Parse(byte[] bytes)
        {
            if (bytes == null)
            {
                throw new DbfFormatException("DBF content is null.");
            }

            if (bytes.Length < HeaderFixedLength + 1)
            {
                throw new DbfFormatException("DBF file is too short to contain a dBASE III header (" + bytes.Length + " bytes).");
            }

            byte version = bytes[0];
            if (version != 0x03 && version != 0x83)
            {
                throw new DbfFormatException(
                    "Unsupported DBF version byte 0x" + version.ToString("X2", CultureInfo.InvariantCulture) + "; expected dBASE III (0x03).");
            }

            int recordCount = BitConverter.ToInt32(bytes, 4);
            int headerLength = BitConverter.ToUInt16(bytes, 8);
            int recordLength = BitConverter.ToUInt16(bytes, 10);

            if (recordCount < 0)
            {
                throw new DbfFormatException("DBF header carries a negative record count (" + recordCount + ").");
            }

            if (headerLength < HeaderFixedLength + 1 || headerLength > bytes.Length)
            {
                throw new DbfFormatException(
                    "DBF header length " + headerLength + " is outside the file (" + bytes.Length + " bytes).");
            }

            List<DbfFieldDefinition> fields = new List<DbfFieldDefinition>();
            int offset = HeaderFixedLength;
            int recordOffset = 1;
            while (true)
            {
                if (offset >= headerLength)
                {
                    throw new DbfFormatException("DBF header has no 0x0D field terminator within the header length.");
                }

                if (bytes[offset] == HeaderTerminator)
                {
                    break;
                }

                if (offset + FieldDescriptorLength > headerLength)
                {
                    throw new DbfFormatException("DBF field descriptor at byte " + offset + " runs past the header length.");
                }

                string name = DecodeFieldName(bytes, offset);
                if (name.Length == 0)
                {
                    throw new DbfFormatException("DBF field descriptor at byte " + offset + " has an empty name.");
                }

                char fieldType = (char)bytes[offset + 11];
                int width = bytes[offset + 16];
                int decimalCount = bytes[offset + 17];
                if (width <= 0)
                {
                    throw new DbfFormatException("DBF field '" + name + "' has a non-positive width (" + width + ").");
                }

                fields.Add(new DbfFieldDefinition(name, fieldType, width, decimalCount, recordOffset));
                recordOffset += width;
                offset += FieldDescriptorLength;
            }

            if (fields.Count == 0)
            {
                throw new DbfFormatException("DBF header declares no fields.");
            }

            int expectedRecordLength = recordOffset;
            if (recordLength != expectedRecordLength)
            {
                throw new DbfFormatException(
                    "DBF header record length " + recordLength + " does not match 1 + sum of field widths (" + expectedRecordLength + ").");
            }

            long recordsBytes = (long)headerLength + (long)recordCount * recordLength;
            if (bytes.Length < recordsBytes)
            {
                throw new DbfFormatException(
                    "DBF file is truncated: header promises " + recordCount + " records of " + recordLength
                    + " bytes (" + recordsBytes + " bytes minimum) but the file has " + bytes.Length + " bytes.");
            }

            byte[] headerBytes = new byte[headerLength];
            Array.Copy(bytes, 0, headerBytes, 0, headerLength);

            DbfTableFile table = new DbfTableFile(fields, new List<DbfRecord>(), headerBytes, new byte[0], false);
            for (int i = 0; i < recordCount; i++)
            {
                int start = headerLength + i * recordLength;
                byte[] raw = new byte[recordLength];
                Array.Copy(bytes, start, raw, 0, recordLength);
                bool deleted = raw[0] == DeletedRecordFlag;
                byte[] stored = raw;
                Dictionary<string, object> values = table.DecodeRecord(stored);
                table.Records.Add(new DbfRecord(i, deleted, stored, values));
            }

            int remainderStart = headerLength + recordCount * recordLength;
            int remainderLength = bytes.Length - remainderStart;
            bool hasEof = remainderLength >= 1 && bytes[remainderStart] == EofMarker;
            int trailerStart = remainderStart + (hasEof ? 1 : 0);
            byte[] trailer = new byte[bytes.Length - trailerStart];
            if (trailer.Length > 0)
            {
                Array.Copy(bytes, trailerStart, trailer, 0, trailer.Length);
            }

            return new DbfTableFile(fields, table.Records, headerBytes, trailer, hasEof);
        }

        public static DbfTableFile ReadFromFile(string path)
        {
            return Parse(File.ReadAllBytes(path));
        }

        /// <summary>
        /// Serializes the table: preserved header bytes with only the record
        /// count patched, every record's current raw bytes, then the EOF
        /// marker iff the source file had one, then any preserved trailer.
        /// </summary>
        public byte[] ToBytes()
        {
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = (byte[])_headerBytes.Clone();
                byte[] countBytes = BitConverter.GetBytes(Records.Count);
                Array.Copy(countBytes, 0, header, 4, 4);
                stream.Write(header, 0, header.Length);
                foreach (DbfRecord record in Records)
                {
                    byte[] raw = record.RawBytes;
                    if (raw == null || raw.Length != RecordLength)
                    {
                        throw new DbfFormatException("Record " + record.Index + " does not have the table record length (" + RecordLength + ").");
                    }

                    stream.Write(raw, 0, raw.Length);
                }

                if (HasEofMarker)
                {
                    stream.WriteByte(EofMarker);
                }

                if (_trailerBytes != null && _trailerBytes.Length > 0)
                {
                    stream.Write(_trailerBytes, 0, _trailerBytes.Length);
                }

                return stream.ToArray();
            }
        }

        /// <summary>Decodes one raw record into ordered field values (char values trimmed of padding).</summary>
        public Dictionary<string, object> DecodeRecord(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length != RecordLength)
            {
                throw new DbfFormatException("Record bytes do not have the table record length (" + RecordLength + ").");
            }

            Dictionary<string, object> values = new Dictionary<string, object>();
            foreach (DbfFieldDefinition field in Fields)
            {
                values[field.Name] = DecodeField(field, rawBytes, field.Offset);
            }

            return values;
        }

        /// <summary>Blank record bytes: live flag plus per-type blank field padding.</summary>
        public byte[] CreateBlankRecordBytes()
        {
            byte[] raw = new byte[RecordLength];
            raw[0] = LiveRecordFlag;
            foreach (DbfFieldDefinition field in Fields)
            {
                byte[] blank = BlankFieldBytes(field);
                Array.Copy(blank, 0, raw, field.Offset, field.Width);
            }

            return raw;
        }

        /// <summary>Overwrites one field's byte slice in a raw record with the encoded value.</summary>
        public void ApplyFieldValue(byte[] rawBytes, DbfFieldDefinition field, object value)
        {
            if (rawBytes == null || rawBytes.Length != RecordLength)
            {
                throw new DbfFormatException("Record bytes do not have the table record length (" + RecordLength + ").");
            }

            byte[] encoded = EncodeField(field, value);
            Array.Copy(encoded, 0, rawBytes, field.Offset, field.Width);
        }

        /// <summary>Encodes a value into exactly field.Width bytes, or throws <see cref="DbfFieldEncodeException"/>.</summary>
        public byte[] EncodeField(DbfFieldDefinition field, object value)
        {
            if (field == null)
            {
                throw new ArgumentNullException(nameof(field));
            }

            switch (char.ToUpperInvariant(field.FieldType))
            {
                case 'N':
                case 'F':
                    return EncodeNumeric(field, value);
                case 'L':
                    return EncodeLogical(field, value);
                case 'D':
                    return EncodeDate(field, value);
                case 'I':
                    return EncodeBinaryInteger(field, value);
                case 'C':
                default:
                    return EncodeCharacter(field, value);
            }
        }

        public static void SetRecordDeleted(byte[] rawBytes, bool deleted)
        {
            rawBytes[0] = deleted ? DeletedRecordFlag : LiveRecordFlag;
        }

        private static byte[] BlankFieldBytes(DbfFieldDefinition field)
        {
            byte[] blank = new byte[field.Width];
            switch (char.ToUpperInvariant(field.FieldType))
            {
                case 'L':
                    for (int i = 0; i < blank.Length; i++)
                    {
                        blank[i] = (byte)'?';
                    }

                    break;
                case 'I':
                case 'Y':
                    for (int i = 0; i < blank.Length; i++)
                    {
                        blank[i] = 0;
                    }

                    break;
                default:
                    for (int i = 0; i < blank.Length; i++)
                    {
                        blank[i] = (byte)' ';
                    }

                    break;
            }

            return blank;
        }

        private byte[] EncodeCharacter(DbfFieldDefinition field, object value)
        {
            string text = ValueToCharacterString(field, value);
            byte[] encoded = EncodeAnsiChecked(field, text, value);
            return PadRightSpaces(encoded, field.Width);
        }

        private byte[] EncodeNumeric(DbfFieldDefinition field, object value)
        {
            string formatted;
            if (value == null || (value is string && ((string)value).Trim().Length == 0))
            {
                formatted = string.Empty;
            }
            else
            {
                decimal number;
                if (!TryToDecimal(value, out number))
                {
                    throw TypeMismatch(field, value, "value is not numeric");
                }

                if (field.DecimalCount > 0)
                {
                    formatted = number.ToString("F" + field.DecimalCount.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                }
                else if (number == decimal.Truncate(number))
                {
                    formatted = number.ToString("F0", CultureInfo.InvariantCulture);
                }
                else
                {
                    formatted = number.ToString("G", CultureInfo.InvariantCulture);
                }
            }

            byte[] encoded = EncodeAnsiChecked(field, formatted, value);
            if (encoded.Length > field.Width)
            {
                throw Overflow(field, encoded.Length, value);
            }

            return PadLeftSpaces(encoded, field.Width);
        }

        private byte[] EncodeLogical(DbfFieldDefinition field, object value)
        {
            char output;
            if (value == null || (value is string && ((string)value).Trim().Length == 0))
            {
                output = '?';
            }
            else if (value is bool)
            {
                output = (bool)value ? 'T' : 'F';
            }
            else if (value is string)
            {
                string text = ((string)value).Trim();
                if (text.Length == 1)
                {
                    char c = char.ToUpperInvariant(text[0]);
                    if (c == 'T' || c == 'Y')
                    {
                        output = 'T';
                    }
                    else if (c == 'F' || c == 'N')
                    {
                        output = 'F';
                    }
                    else if (c == '?')
                    {
                        output = '?';
                    }
                    else
                    {
                        throw TypeMismatch(field, value, "value is not a logical");
                    }
                }
                else if (string.Equals(text, "TRUE", StringComparison.OrdinalIgnoreCase))
                {
                    output = 'T';
                }
                else if (string.Equals(text, "FALSE", StringComparison.OrdinalIgnoreCase))
                {
                    output = 'F';
                }
                else
                {
                    throw TypeMismatch(field, value, "value is not a logical");
                }
            }
            else if (IsNumericValue(value))
            {
                decimal number;
                if (TryToDecimal(value, out number) && number == 0m)
                {
                    output = 'F';
                }
                else if (TryToDecimal(value, out number) && number == 1m)
                {
                    output = 'T';
                }
                else
                {
                    throw TypeMismatch(field, value, "value is not a logical");
                }
            }
            else
            {
                throw TypeMismatch(field, value, "value is not a logical");
            }

            byte[] encoded = new byte[field.Width];
            for (int i = 0; i < encoded.Length; i++)
            {
                encoded[i] = (byte)' ';
            }

            if (encoded.Length > 0)
            {
                encoded[0] = (byte)output;
            }

            return encoded;
        }

        private byte[] EncodeDate(DbfFieldDefinition field, object value)
        {
            string formatted;
            if (value == null || (value is string && ((string)value).Trim().Length == 0))
            {
                formatted = string.Empty;
            }
            else if (value is DateTime)
            {
                formatted = ((DateTime)value).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            }
            else if (value is string)
            {
                string text = ((string)value).Trim();
                DateTime parsed;
                if (DateTime.TryParseExact(text, new[] { "yyyyMMdd", "yyyy-MM-dd", "yyyy/MM/dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                {
                    formatted = parsed.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                }
                else
                {
                    throw TypeMismatch(field, value, "value is not a date (expected yyyy-MM-dd or yyyyMMdd)");
                }
            }
            else
            {
                throw TypeMismatch(field, value, "value is not a date");
            }

            byte[] encoded = EncodeAnsiChecked(field, formatted, value);
            if (encoded.Length > field.Width)
            {
                throw Overflow(field, encoded.Length, value);
            }

            return PadRightSpaces(encoded, field.Width);
        }

        private byte[] EncodeBinaryInteger(DbfFieldDefinition field, object value)
        {
            if (field.Width != 4)
            {
                throw TypeMismatch(field, value, "binary integer field width is not 4");
            }

            if (value == null || (value is string && ((string)value).Trim().Length == 0))
            {
                return new byte[4];
            }

            decimal number;
            if (!TryToDecimal(value, out number) || number != decimal.Truncate(number) || number < int.MinValue || number > int.MaxValue)
            {
                throw TypeMismatch(field, value, "value is not a 32-bit integer");
            }

            return BitConverter.GetBytes((int)number);
        }

        private static object DecodeField(DbfFieldDefinition field, byte[] rawBytes, int offset)
        {
            switch (char.ToUpperInvariant(field.FieldType))
            {
                case 'N':
                case 'F':
                    return DecodeNumeric(field, rawBytes, offset);
                case 'L':
                    return DecodeLogical(rawBytes, offset);
                case 'D':
                    return DecodeDate(rawBytes, offset);
                case 'I':
                    if (field.Width == 4)
                    {
                        return BitConverter.ToInt32(rawBytes, offset);
                    }

                    return DecodeCharacter(field, rawBytes, offset);
                case 'C':
                default:
                    return DecodeCharacter(field, rawBytes, offset);
            }
        }

        private static string DecodeCharacter(DbfFieldDefinition field, byte[] rawBytes, int offset)
        {
            string text = AnsiEncoding.GetString(rawBytes, offset, field.Width);
            return text.TrimEnd(' ', '\0');
        }

        private static object DecodeNumeric(DbfFieldDefinition field, byte[] rawBytes, int offset)
        {
            string text = AnsiEncoding.GetString(rawBytes, offset, field.Width).Trim();
            if (text.Length == 0)
            {
                return null;
            }

            long integer;
            if (field.DecimalCount == 0 && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
            {
                return integer;
            }

            double number;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return field.DecimalCount == 0 && number == Math.Truncate(number) && Math.Abs(number) <= long.MaxValue
                    ? (object)(long)number
                    : number;
            }

            return text;
        }

        private static object DecodeLogical(byte[] rawBytes, int offset)
        {
            if (offset >= rawBytes.Length)
            {
                return null;
            }

            char c = char.ToUpperInvariant((char)rawBytes[offset]);
            if (c == 'T' || c == 'Y')
            {
                return true;
            }

            if (c == 'F' || c == 'N')
            {
                return false;
            }

            return null;
        }

        private static object DecodeDate(byte[] rawBytes, int offset)
        {
            int available = Math.Min(8, rawBytes.Length - offset);
            if (available <= 0)
            {
                return null;
            }

            string text = AnsiEncoding.GetString(rawBytes, offset, available).Trim();
            if (text.Length == 0)
            {
                return null;
            }

            DateTime parsed;
            if (DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                return parsed;
            }

            return text;
        }

        private static string ValueToCharacterString(DbfFieldDefinition field, object value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            string text = value as string;
            if (text != null)
            {
                return text;
            }

            if (value is bool)
            {
                return (bool)value ? "TRUE" : "FALSE";
            }

            if (value is DateTime)
            {
                return ((DateTime)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            if (IsNumericValue(value))
            {
                IFormattable formattable = value as IFormattable;
                return formattable != null
                    ? formattable.ToString(null, CultureInfo.InvariantCulture)
                    : Convert.ToString(value, CultureInfo.InvariantCulture);
            }

            throw TypeMismatch(field, value, "value of type " + value.GetType().Name + " cannot be stored in a character field");
        }

        private static byte[] EncodeAnsiChecked(DbfFieldDefinition field, string text, object originalValue)
        {
            byte[] encoded;
            try
            {
                encoded = AnsiEncoding.GetBytes(text ?? string.Empty);
            }
            catch (EncoderFallbackException ex)
            {
                throw new DbfFieldEncodeException(
                    DbfFieldEncodeErrorKind.UnmappableCharacter,
                    field.Name,
                    field.Width,
                    -1,
                    originalValue,
                    "Field '" + field.Name + "' value contains a character that cannot be encoded in system ANSI (CP1252): " + ex.Message);
            }

            if (encoded.Length > field.Width)
            {
                throw Overflow(field, encoded.Length, originalValue);
            }

            return encoded;
        }

        private static DbfFieldEncodeException Overflow(DbfFieldDefinition field, int byteLength, object value)
        {
            return new DbfFieldEncodeException(
                DbfFieldEncodeErrorKind.Overflow,
                field.Name,
                field.Width,
                byteLength,
                value,
                "Field '" + field.Name + "' value is " + byteLength + " byte(s) encoded in system ANSI but the field width is " + field.Width + ".");
        }

        private static DbfFieldEncodeException TypeMismatch(DbfFieldDefinition field, object value, string reason)
        {
            return new DbfFieldEncodeException(
                DbfFieldEncodeErrorKind.TypeMismatch,
                field.Name,
                field.Width,
                -1,
                value,
                "Field '" + field.Name + "' (" + field.FieldType + "): " + reason + ".");
        }

        private static bool IsNumericValue(object value)
        {
            return value is sbyte || value is byte || value is short || value is ushort
                || value is int || value is uint || value is long || value is ulong
                || value is float || value is double || value is decimal;
        }

        private static bool TryToDecimal(object value, out decimal result)
        {
            result = 0m;
            if (value == null || value is bool)
            {
                return false;
            }

            string text = value as string;
            if (text != null)
            {
                return decimal.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
            }

            if (value is double)
            {
                double d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d))
                {
                    return false;
                }
            }

            if (value is float)
            {
                float f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    return false;
                }
            }

            try
            {
                result = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static byte[] PadRightSpaces(byte[] encoded, int width)
        {
            if (encoded.Length == width)
            {
                return encoded;
            }

            byte[] padded = new byte[width];
            for (int i = 0; i < padded.Length; i++)
            {
                padded[i] = (byte)' ';
            }

            Array.Copy(encoded, 0, padded, 0, encoded.Length);
            return padded;
        }

        private static byte[] PadLeftSpaces(byte[] encoded, int width)
        {
            if (encoded.Length == width)
            {
                return encoded;
            }

            byte[] padded = new byte[width];
            for (int i = 0; i < padded.Length; i++)
            {
                padded[i] = (byte)' ';
            }

            Array.Copy(encoded, 0, padded, width - encoded.Length, encoded.Length);
            return padded;
        }

        private static string DecodeFieldName(byte[] bytes, int offset)
        {
            int length = 0;
            while (length < 11 && bytes[offset + length] != 0)
            {
                length++;
            }

            return AnsiEncoding.GetString(bytes, offset, length).Trim();
        }

        private static Encoding CreateAnsiEncoding()
        {
            return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
        }
    }
}
