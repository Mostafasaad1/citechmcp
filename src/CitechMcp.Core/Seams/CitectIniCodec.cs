using System;
using System.Text;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// UTF-8 BOM-safe <c>citect.ini</c> byte/text conversion (ticket #37),
    /// shared by the Server Runtime lifecycle lane and Core
    /// <c>configure_computer_setup</c> (ticket #40) so the BOM rules exist
    /// exactly once. Lifted verbatim from the adapter's former decode/encode
    /// helpers: decoding strips a UTF-8 BOM (otherwise U+FEFF at index 0 hides
    /// a first-line <c>[CtEdit]</c> header from section parsers), and encoding
    /// preserves a BOM found in the original bytes byte-for-byte around the
    /// new text. Without a BOM, <see cref="Encoding.Default"/> round-trips the
    /// install ini's ANSI/ASCII byte layout.
    /// </summary>
    public static class CitectIniCodec
    {
        public static string DecodeIniBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return string.Empty;
            }

            // ANSI (Encoding.Default) round-trips the install ini's ASCII
            // byte layout; a UTF-8 BOM is honoured when present — and
            // STRIPPED, otherwise U+FEFF at index 0 hides a first-line
            // "[CtEdit]" header from the section parser.
            if (HasUtf8Bom(bytes))
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }

            return Encoding.Default.GetString(bytes);
        }

        public static byte[] EncodeIniBytes(string text, byte[] originalBytes)
        {
            if (HasUtf8Bom(originalBytes))
            {
                // Preserve the UTF-8 BOM byte-for-byte around the text.
                byte[] textBytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
                var result = new byte[3 + textBytes.Length];
                result[0] = 0xEF;
                result[1] = 0xBB;
                result[2] = 0xBF;
                Buffer.BlockCopy(textBytes, 0, result, 3, textBytes.Length);
                return result;
            }

            return Encoding.Default.GetBytes(text ?? string.Empty);
        }

        /// <summary>True when <paramref name="bytes"/> starts with the UTF-8 BOM (EF BB BF).</summary>
        public static bool HasUtf8Bom(byte[] bytes)
        {
            return bytes != null && bytes.Length >= 3
                && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        }
    }
}
