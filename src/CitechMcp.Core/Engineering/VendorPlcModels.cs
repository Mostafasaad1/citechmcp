using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CitechMcp.Core.Engineering
{
    /// <summary>
    /// Shared models and helpers for native Vendor PLC Export ingestion
    /// (<c>import_io_list</c> Issue #79): normalized canonical rows, structured
    /// skipped-row entries, secure XML loading, and deterministic Citect tag
    /// name sanitization. Parsers are pure offline and never touch files.
    /// </summary>
    internal sealed class VendorSkippedRow
    {
        public string SourceName = string.Empty;
        public string Reason = string.Empty;
        public string Detail = string.Empty;

        public Dictionary<string, object> ToDictionary()
        {
            Dictionary<string, object> entry = new Dictionary<string, object>
            {
                { "source_name", SourceName ?? string.Empty },
                { "reason", Reason ?? string.Empty }
            };
            if (!string.IsNullOrWhiteSpace(Detail))
            {
                entry["detail"] = Detail;
            }

            return entry;
        }
    }

    internal sealed class VendorParseResult
    {
        public string DetectedFormat = "canonical";
        public readonly List<Dictionary<string, object>> Rows = new List<Dictionary<string, object>>();
        public readonly List<VendorSkippedRow> SkippedRows = new List<VendorSkippedRow>();
        public readonly List<string> Warnings = new List<string>();

        public void AddSkipped(string sourceName, string reason, string detail, string warningPrefix)
        {
            VendorSkippedRow skipped = new VendorSkippedRow
            {
                SourceName = sourceName ?? string.Empty,
                Reason = reason ?? string.Empty,
                Detail = detail ?? string.Empty
            };
            SkippedRows.Add(skipped);
            string warning = warningPrefix + " skipped '" + skipped.SourceName + "' (" + skipped.Reason + ")";
            if (!string.IsNullOrWhiteSpace(skipped.Detail))
            {
                warning += ": " + skipped.Detail;
            }

            Warnings.Add(warning);
        }

        public List<object> SkippedAsObjects()
        {
            List<object> list = new List<object>();
            foreach (VendorSkippedRow skipped in SkippedRows)
            {
                list.Add(skipped.ToDictionary());
            }

            return list;
        }
    }

    internal sealed class VendorPlcParseException : Exception
    {
        public VendorPlcParseException(string message)
            : base(message)
        {
        }
    }

    internal static class VendorPlcNaming
    {
        /// <summary>
        /// Sanitizes a raw name to a valid Citect identifier
        /// (<c>[A-Za-z0-9_]</c>, no leading digit, underscores collapsed and
        /// trimmed). Returns <c>"Tag"</c> when nothing usable remains.
        /// </summary>
        public static string Sanitize(string raw)
        {
            string core = SanitizeCore(raw);
            if (core.Length == 0)
            {
                return "Tag";
            }

            return core;
        }

        /// <summary>Sanitizes without the "Tag" fallback; empty stays empty.</summary>
        public static string SanitizeCore(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            StringBuilder builder = new StringBuilder();
            foreach (char c in raw.Trim())
            {
                char mapped;
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    mapped = c;
                }
                else
                {
                    mapped = '_';
                }

                if (mapped == '_')
                {
                    if (builder.Length == 0)
                    {
                        continue;
                    }

                    if (builder[builder.Length - 1] == '_')
                    {
                        continue;
                    }
                }

                builder.Append(mapped);
            }

            while (builder.Length > 0 && builder[builder.Length - 1] == '_')
            {
                builder.Length -= 1;
            }

            string core = builder.ToString();
            if (core.Length > 0 && core[0] >= '0' && core[0] <= '9')
            {
                core = "_" + core;
            }

            return core;
        }

        /// <summary>
        /// Prepends a sanitized <paramref name="tagPrefix"/> to an already
        /// sanitized tag name, joined by a single underscore. An empty or
        /// all-illegal prefix leaves the name untouched.
        /// </summary>
        public static string ApplyPrefix(string tagPrefix, string sanitizedName)
        {
            string prefix = SanitizeCore(tagPrefix);
            string name = sanitizedName ?? string.Empty;
            if (prefix.Length == 0)
            {
                return name;
            }

            string trimmedName = name.TrimStart('_');
            if (trimmedName.Length == 0)
            {
                return prefix;
            }

            return prefix + "_" + trimmedName;
        }

        /// <summary>Builds a canonical vendor row dictionary.</summary>
        public static Dictionary<string, object> MakeRow(string name, string type, string unit, string addr, string comment)
        {
            Dictionary<string, object> row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                { "name", name ?? string.Empty },
                { "type", type ?? string.Empty },
                { "unit", unit ?? string.Empty },
                { "addr", addr ?? string.Empty }
            };
            if (!string.IsNullOrWhiteSpace(comment))
            {
                row["comment"] = comment.Trim();
            }

            return row;
        }
    }

    internal static class VendorXml
    {
        public const int MaxXmlCharacters = 32 * 1024 * 1024;

        /// <summary>
        /// Loads XML with DTDs prohibited and no resolver (XXE-safe), with a
        /// bounded document size. Throws <see cref="VendorPlcParseException"/>
        /// on any malformation.
        /// </summary>
        public static XDocument LoadSecure(string xml, string sourceDescription)
        {
            if (string.IsNullOrWhiteSpace(xml))
            {
                throw new VendorPlcParseException(sourceDescription + " XML content must not be empty.");
            }

            if (xml.Length > MaxXmlCharacters)
            {
                throw new VendorPlcParseException(
                    sourceDescription + " XML content exceeds the maximum supported size of "
                    + MaxXmlCharacters + " characters.");
            }

            if (xml.Length > 0 && xml[0] == '\uFEFF')
            {
                xml = xml.Substring(1);
            }

            XmlReaderSettings settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmlCharacters,
                IgnoreWhitespace = false
            };

            try
            {
                using (StringReader stringReader = new StringReader(xml))
                using (XmlReader reader = XmlReader.Create(stringReader, settings))
                {
                    return XDocument.Load(reader);
                }
            }
            catch (XmlException ex)
            {
                throw new VendorPlcParseException(sourceDescription + " XML is malformed: " + ex.Message);
            }
            catch (Exception ex)
            {
                if (ex is VendorPlcParseException)
                {
                    throw;
                }

                throw new VendorPlcParseException(sourceDescription + " XML could not be parsed: " + ex.Message);
            }
        }

        public static string Attr(XElement element, params string[] names)
        {
            if (element == null)
            {
                return string.Empty;
            }

            foreach (XAttribute attribute in element.Attributes())
            {
                foreach (string wanted in names)
                {
                    if (string.Equals(attribute.Name.LocalName, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        return (attribute.Value ?? string.Empty).Trim();
                    }
                }
            }

            return string.Empty;
        }

        public static XElement FirstChild(XElement element, string localName)
        {
            if (element == null)
            {
                return null;
            }

            foreach (XElement child in element.Elements())
            {
                if (string.Equals(child.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                {
                    return child;
                }
            }

            return null;
        }

        public static List<XElement> Children(XElement element, string localName)
        {
            List<XElement> list = new List<XElement>();
            if (element == null)
            {
                return list;
            }

            foreach (XElement child in element.Elements())
            {
                if (string.Equals(child.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(child);
                }
            }

            return list;
        }

        public static List<XElement> Descendants(XElement element, string localName)
        {
            List<XElement> list = new List<XElement>();
            if (element == null)
            {
                return list;
            }

            foreach (XElement descendant in element.Descendants())
            {
                if (string.Equals(descendant.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(descendant);
                }
            }

            return list;
        }

        public static List<XElement> DescendantsAndSelf(XElement element, string localName)
        {
            List<XElement> list = new List<XElement>();
            if (element == null)
            {
                return list;
            }

            foreach (XElement candidate in element.DescendantsAndSelf())
            {
                if (string.Equals(candidate.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(candidate);
                }
            }

            return list;
        }

        public static string ChildText(XElement element, string localName)
        {
            XElement child = FirstChild(element, localName);
            if (child == null)
            {
                return string.Empty;
            }

            return (child.Value ?? string.Empty).Trim();
        }
    }
}
