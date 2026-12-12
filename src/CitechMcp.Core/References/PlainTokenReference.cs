namespace CitechMcp.Core.References
{
    /// <summary>
    /// Unified plain-token reference rule shared by the Alarm and Trend
    /// services (lifted from AlarmService in ticket #22; single definition,
    /// used by both). A value is a plain token when it is an optional
    /// single leading backslash followed by one or more identifier
    /// segments (<c>[A-Za-z_][A-Za-z0-9_]*</c> each) separated by '.' or
    /// '\'. Anything with spaces, operators, parens, quotes, empty
    /// segments, or a doubled leading backslash is expression-shaped, not
    /// plain: plain tokens must resolve to a live Variable Tag, while
    /// expression-shaped values pass with a non-blocking warning.
    /// </summary>
    internal static class PlainTokenReference
    {
        public static bool IsPlainToken(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            string candidate = StripLeadingBackslash(value);
            if (candidate.Length == 0)
            {
                return false;
            }

            int segmentStart = 0;
            for (int i = 0; i <= candidate.Length; i++)
            {
                if (i != candidate.Length && candidate[i] != '.' && candidate[i] != '\\')
                {
                    continue;
                }

                if (i == segmentStart)
                {
                    return false;
                }

                if (!IsIdentifierStart(candidate[segmentStart]))
                {
                    return false;
                }

                for (int j = segmentStart + 1; j < i; j++)
                {
                    char c = candidate[j];
                    if (!IsIdentifierStart(c) && !(c >= '0' && c <= '9'))
                    {
                        return false;
                    }
                }

                segmentStart = i + 1;
            }

            return true;
        }

        /// <summary>Removes one optional leading backslash (resolution comparison key).</summary>
        public static string StripLeadingBackslash(string value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            return value.StartsWith("\\", System.StringComparison.Ordinal)
                ? value.Substring(1)
                : value;
        }

        private static bool IsIdentifierStart(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
        }
    }
}
