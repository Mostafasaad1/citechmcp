using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CitechMcp.Core.Engineering
{
    /// <summary>
    /// Siemens TIA Portal parsers for <c>import_io_list</c> (Issue #79):
    /// <c>tia_csv</c> tag-table CSVs (BOM tolerated, comma/semicolon delimiter
    /// auto-detection, RFC-4180 quoting) and <c>tia_xml</c> SimaticML /
    /// TIA Openness XML (<c>SW.Tags.PlcTag</c> and
    /// <c>SW.Blocks.GlobalDB</c> static members), converting Siemens types and
    /// logical addresses to Citect <c>S7NT</c>/<c>S7TCP</c> syntax. Unsupported
    /// types, addresses, and offset-less DB members become structured skipped
    /// rows. Pure offline parsing; no file or Citect access.
    /// </summary>
    internal static class SiemensTiaParser
    {
        // --------------------------------------------------------------
        // Type mapping
        // --------------------------------------------------------------

        public static bool TryMapDataType(string siemensType, out string citectType)
        {
            citectType = null;
            string raw = (siemensType ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                return false;
            }

            string upper = raw.ToUpperInvariant();
            if (upper.StartsWith("STRING[", StringComparison.Ordinal)
                || upper.StartsWith("WSTRING[", StringComparison.Ordinal))
            {
                citectType = "STRING";
                return true;
            }

            switch (upper)
            {
                case "BOOL":
                    citectType = "DIGITAL";
                    return true;
                case "BYTE":
                    citectType = "BYTE";
                    return true;
                case "INT":
                case "SINT":
                    citectType = "INT";
                    return true;
                case "WORD":
                case "UINT":
                case "USINT":
                    citectType = "UINT";
                    return true;
                case "DINT":
                    citectType = "LONG";
                    return true;
                case "DWORD":
                case "UDINT":
                    citectType = "ULONG";
                    return true;
                case "REAL":
                case "LREAL":
                    citectType = "REAL";
                    return true;
                case "STRING":
                case "WSTRING":
                    citectType = "STRING";
                    return true;
                default:
                    return false;
            }
        }

        // --------------------------------------------------------------
        // Address conversion
        // --------------------------------------------------------------

        public static bool TryConvertAddress(string logicalAddress, string citectType, out string converted)
        {
            return TryConvertAddress(logicalAddress, citectType, false, out converted);
        }

        /// <summary>
        /// Converts one TIA logical address. When <paramref name="s7NtSyntax"/>
        /// is true (target IO Device protocol is the S7NT family, Issue #81 /
        /// ADR-0025 Probe 1) DB addresses use the locked
        /// <c>DB&lt;db&gt;,&lt;byte&gt;[.&lt;bit&gt;]</c> form with no type suffix
        /// (<c>DB10,0.0</c>, <c>DB10,2</c>, <c>DB10,4</c>) instead of the
        /// generic S7TCP forms (<c>DB10,X0.0</c>, <c>DB10,INT2</c>,
        /// <c>DB10,REAL4</c>).
        /// </summary>
        public static bool TryConvertAddress(string logicalAddress, string citectType, bool s7NtSyntax, out string converted)
        {
            converted = null;
            string raw = (logicalAddress ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                return false;
            }

            // Remove all whitespace (exports are inconsistent about spaces).
            StringBuilder compact = new StringBuilder();
            foreach (char c in raw)
            {
                if (!char.IsWhiteSpace(c))
                {
                    compact.Append(c);
                }
            }

            string value = compact.ToString();

            // Already-Citect DB form: DB10,X0.0 / DB10,INT2 / DB10,REAL4 ...
            Match citectDb = Regex.Match(value, "^DB(\\d+),(.+)$", RegexOptions.IgnoreCase);
            if (citectDb.Success)
            {
                if (s7NtSyntax)
                {
                    // Strip any type-suffix letters (X/B/W/D/INT/REAL/...):
                    // S7NT is DB<db>,<byte>[.<bit>] only (E2014 otherwise).
                    Match inner = Regex.Match(
                        citectDb.Groups[2].Value.Trim(),
                        "^([A-Za-z]*)(\\d+)(?:\\.(\\d+))?$",
                        RegexOptions.CultureInvariant);
                    if (inner.Success)
                    {
                        converted = "DB" + citectDb.Groups[1].Value + "," + inner.Groups[2].Value
                            + (inner.Groups[3].Success ? "." + inner.Groups[3].Value : string.Empty);
                        return true;
                    }
                }

                converted = "DB" + citectDb.Groups[1].Value + "," + citectDb.Groups[2].Value.Trim();
                return true;
            }

            if (value.StartsWith("%", StringComparison.Ordinal))
            {
                value = value.Substring(1);
            }

            if (value.Length == 0)
            {
                return false;
            }

            // Siemens DB forms.
            Match dbBit = Regex.Match(value, "^DB(\\d+)\\.DBX(\\d+)\\.(\\d+)$", RegexOptions.IgnoreCase);
            if (dbBit.Success)
            {
                converted = "DB" + dbBit.Groups[1].Value + "," + (s7NtSyntax ? string.Empty : "X")
                    + dbBit.Groups[2].Value + "." + dbBit.Groups[3].Value;
                return true;
            }

            Match dbByte = Regex.Match(value, "^DB(\\d+)\\.DBB(\\d+)$", RegexOptions.IgnoreCase);
            if (dbByte.Success)
            {
                converted = "DB" + dbByte.Groups[1].Value + "," + (s7NtSyntax ? string.Empty : "B") + dbByte.Groups[2].Value;
                return true;
            }

            Match dbWord = Regex.Match(value, "^DB(\\d+)\\.DBW(\\d+)$", RegexOptions.IgnoreCase);
            if (dbWord.Success)
            {
                string prefix = s7NtSyntax
                    ? string.Empty
                    : (string.Equals(citectType, "INT", StringComparison.OrdinalIgnoreCase) ? "INT" : "W");
                converted = "DB" + dbWord.Groups[1].Value + "," + prefix + dbWord.Groups[2].Value;
                return true;
            }

            Match dbDword = Regex.Match(value, "^DB(\\d+)\\.DBD(\\d+)$", RegexOptions.IgnoreCase);
            if (dbDword.Success)
            {
                string prefix = s7NtSyntax
                    ? string.Empty
                    : (string.Equals(citectType, "REAL", StringComparison.OrdinalIgnoreCase) ? "REAL" : "D");
                converted = "DB" + dbDword.Groups[1].Value + "," + prefix + dbDword.Groups[2].Value;
                return true;
            }

            Match dbGenericBit = Regex.Match(value, "^DB(\\d+)\\.DB(\\d+)\\.(\\d+)$", RegexOptions.IgnoreCase);
            if (dbGenericBit.Success)
            {
                converted = "DB" + dbGenericBit.Groups[1].Value + "," + (s7NtSyntax ? string.Empty : "X")
                    + dbGenericBit.Groups[2].Value + "." + dbGenericBit.Groups[3].Value;
                return true;
            }

            // Non-DB absolute forms: %IB1, %IW2, %ID4, %I0.0, %M10.0, %MW20, %MD24 ...
            Match areaByte = Regex.Match(value, "^([IQM])B(\\d+)$", RegexOptions.IgnoreCase);
            if (areaByte.Success)
            {
                converted = areaByte.Groups[1].Value.ToUpperInvariant() + "B" + areaByte.Groups[2].Value;
                return true;
            }

            Match areaWord = Regex.Match(value, "^([IQM])W(\\d+)$", RegexOptions.IgnoreCase);
            if (areaWord.Success)
            {
                converted = areaWord.Groups[1].Value.ToUpperInvariant() + "W" + areaWord.Groups[2].Value;
                return true;
            }

            Match areaDword = Regex.Match(value, "^([IQM])D(\\d+)$", RegexOptions.IgnoreCase);
            if (areaDword.Success)
            {
                converted = areaDword.Groups[1].Value.ToUpperInvariant() + "D" + areaDword.Groups[2].Value;
                return true;
            }

            Match areaBit = Regex.Match(value, "^([IQM])(\\d+)\\.(\\d+)$", RegexOptions.IgnoreCase);
            if (areaBit.Success)
            {
                converted = areaBit.Groups[1].Value.ToUpperInvariant() + areaBit.Groups[2].Value + "." + areaBit.Groups[3].Value;
                return true;
            }

            Match areaPlain = Regex.Match(value, "^([IQM])(\\d+)$", RegexOptions.IgnoreCase);
            if (areaPlain.Success)
            {
                converted = areaPlain.Groups[1].Value.ToUpperInvariant() + areaPlain.Groups[2].Value;
                return true;
            }

            return false;
        }

        // --------------------------------------------------------------
        // tia_csv
        // --------------------------------------------------------------

        public static bool IsTiaCsvContent(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return false;
            }

            try
            {
                List<List<string>> records = ParseCsvRecords(content, DetectDelimiter(content), "TIA CSV");
                List<string> headers = FirstNonBlank(records);
                if (headers == null)
                {
                    return false;
                }

                HashSet<string> normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string header in headers)
                {
                    normalized.Add(NormalizeHeader(header));
                }

                bool hasName = normalized.Contains("name") || normalized.Contains("symbol");
                bool hasDataType = normalized.Contains("data type") || normalized.Contains("datatype") || normalized.Contains("data_type");
                bool hasLogicalAddress = normalized.Contains("logical address") || normalized.Contains("logicaladdress");
                return hasName && hasDataType && hasLogicalAddress;
            }
            catch (VendorPlcParseException)
            {
                return false;
            }
        }

        public static VendorParseResult ParseCsv(string content, string defaultUnit, string tagPrefix)
        {
            return ParseCsv(content, defaultUnit, tagPrefix, false);
        }

        public static VendorParseResult ParseCsv(string content, string defaultUnit, string tagPrefix, bool s7NtSyntax)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                throw new VendorPlcParseException("TIA CSV content must not be empty.");
            }

            VendorParseResult result = new VendorParseResult { DetectedFormat = "tia_csv" };
            List<List<string>> records = ParseCsvRecords(content, DetectDelimiter(content), "TIA CSV");
            List<List<string>> nonBlank = new List<List<string>>();
            foreach (List<string> record in records)
            {
                if (!IsAllBlank(record))
                {
                    nonBlank.Add(record);
                }
            }

            if (nonBlank.Count == 0)
            {
                throw new VendorPlcParseException("TIA CSV content must contain a header row and at least one data row.");
            }

            List<string> headers = nonBlank[0];
            int nameIndex = FindHeader(headers, "name", "symbol");
            int typeIndex = FindHeader(headers, "data type", "datatype", "data_type", "type");
            int addressIndex = FindHeader(headers, "logical address", "logicaladdress", "address");
            int commentIndex = FindHeader(headers, "comment", "description");
            if (nameIndex < 0 || typeIndex < 0 || addressIndex < 0)
            {
                throw new VendorPlcParseException(
                    "TIA CSV header must contain 'Name', 'Data Type', and 'Logical Address' columns; got: "
                    + string.Join(", ", headers.ToArray()) + ".");
            }

            for (int r = 1; r < nonBlank.Count; r++)
            {
                List<string> record = nonBlank[r];
                int dataIndex = r - 1;
                string name = GetCell(record, nameIndex).Trim();
                if (record.Count > headers.Count)
                {
                    result.AddSkipped(
                        name.Length > 0 ? name : ("csv row " + (dataIndex + 1)),
                        "malformed_row",
                        "CSV data row " + (dataIndex + 1) + " has " + record.Count + " fields but the header defines "
                        + headers.Count + "; quote fields containing the delimiter.",
                        "Siemens TIA CSV");
                    continue;
                }

                if (name.Length == 0)
                {
                    result.AddSkipped(
                        "csv row " + (dataIndex + 1),
                        "missing_name",
                        "TIA CSV row " + (dataIndex + 1) + " has an empty Name.",
                        "Siemens TIA CSV");
                    continue;
                }

                string siemensType = GetCell(record, typeIndex).Trim();
                string citectType;
                if (!TryMapDataType(siemensType, out citectType))
                {
                    result.AddSkipped(
                        name,
                        "unsupported_type",
                        "Siemens data type '" + siemensType + "' has no Citect type mapping.",
                        "Siemens TIA CSV");
                    continue;
                }

                string logicalAddress = GetCell(record, addressIndex).Trim();
                string converted;
                if (!TryConvertAddress(logicalAddress, citectType, s7NtSyntax, out converted))
                {
                    result.AddSkipped(
                        name,
                        "unsupported_address",
                        "Logical address '" + logicalAddress + "' could not be converted to Citect S7NT/S7TCP syntax.",
                        "Siemens TIA CSV");
                    continue;
                }

                string comment = commentIndex >= 0 ? GetCell(record, commentIndex).Trim() : string.Empty;
                string tagName = VendorPlcNaming.ApplyPrefix(tagPrefix, VendorPlcNaming.Sanitize(name));
                result.Rows.Add(VendorPlcNaming.MakeRow(tagName, citectType, defaultUnit ?? string.Empty, converted, comment));
            }

            return result;
        }

        private static string NormalizeHeader(string header)
        {
            string normalized = (header ?? string.Empty).Trim();
            if (normalized.Length > 0 && normalized[0] == '\uFEFF')
            {
                normalized = normalized.Substring(1).Trim();
            }

            return normalized.ToLowerInvariant();
        }

        private static int FindHeader(List<string> headers, params string[] aliases)
        {
            for (int i = 0; i < headers.Count; i++)
            {
                string normalized = NormalizeHeader(headers[i]);
                foreach (string alias in aliases)
                {
                    if (string.Equals(normalized, alias, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        private static string GetCell(List<string> record, int index)
        {
            if (index < 0 || index >= record.Count)
            {
                return string.Empty;
            }

            return record[index] ?? string.Empty;
        }

        private static bool IsAllBlank(List<string> record)
        {
            foreach (string field in record)
            {
                if (!string.IsNullOrWhiteSpace(field))
                {
                    return false;
                }
            }

            return true;
        }

        private static List<string> FirstNonBlank(List<List<string>> records)
        {
            foreach (List<string> record in records)
            {
                if (!IsAllBlank(record))
                {
                    return record;
                }
            }

            return null;
        }

        /// <summary>Auto-detects comma vs semicolon from the first non-blank line.</summary>
        private static char DetectDelimiter(string content)
        {
            string text = content ?? string.Empty;
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text.Substring(1);
            }

            int commas = 0;
            int semicolons = 0;
            bool inQuotes = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n' || c == '\r')
                {
                    if (commas > 0 || semicolons > 0)
                    {
                        break;
                    }

                    continue;
                }

                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (inQuotes)
                {
                    continue;
                }

                if (c == ',')
                {
                    commas++;
                }
                else if (c == ';')
                {
                    semicolons++;
                }
            }

            return semicolons > commas ? ';' : ',';
        }

        private static List<List<string>> ParseCsvRecords(string content, char delimiter, string sourceDescription)
        {
            string text = content ?? string.Empty;
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text.Substring(1);
            }

            List<List<string>> records = new List<List<string>>();
            List<string> row = new List<string>();
            StringBuilder field = new StringBuilder();
            bool inQuotes = false;
            bool fieldStarted = false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        field.Append(c);
                    }

                    continue;
                }

                if (c == '"' && field.Length == 0 && !fieldStarted)
                {
                    inQuotes = true;
                    fieldStarted = true;
                }
                else if (c == delimiter)
                {
                    row.Add(field.ToString());
                    field.Length = 0;
                    fieldStarted = false;
                }
                else if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    row.Add(field.ToString());
                    records.Add(row);
                    row = new List<string>();
                    field.Length = 0;
                    fieldStarted = false;
                }
                else if (c == '\n')
                {
                    row.Add(field.ToString());
                    records.Add(row);
                    row = new List<string>();
                    field.Length = 0;
                    fieldStarted = false;
                }
                else
                {
                    field.Append(c);
                    fieldStarted = true;
                }
            }

            if (inQuotes)
            {
                throw new VendorPlcParseException(sourceDescription + " content contains an unterminated quoted field.");
            }

            if (field.Length > 0 || fieldStarted || row.Count > 0)
            {
                row.Add(field.ToString());
                records.Add(row);
            }

            return records;
        }

        // --------------------------------------------------------------
        // tia_xml (SimaticML)
        // --------------------------------------------------------------

        public static VendorParseResult ParseXml(string xml, string defaultUnit, string tagPrefix)
        {
            return ParseXml(xml, defaultUnit, tagPrefix, false);
        }

        public static VendorParseResult ParseXml(string xml, string defaultUnit, string tagPrefix, bool s7NtSyntax)
        {
            XDocument document = VendorXml.LoadSecure(xml, "TIA XML");
            XElement root = document.Root;
            if (root == null)
            {
                throw new VendorPlcParseException("TIA XML content has no root element.");
            }

            if (string.Equals(root.Name.LocalName, "RSLogix5000Content", StringComparison.OrdinalIgnoreCase))
            {
                throw new VendorPlcParseException("Content is a Rockwell L5X export (<RSLogix5000Content>), not TIA SimaticML XML.");
            }

            VendorParseResult result = new VendorParseResult { DetectedFormat = "tia_xml" };

            List<XElement> plcTags = VendorXml.DescendantsAndSelf(root, "SW.Tags.PlcTag");
            foreach (XElement plcTag in plcTags)
            {
                ParsePlcTag(result, plcTag, defaultUnit ?? string.Empty, tagPrefix ?? string.Empty, s7NtSyntax);
            }

            List<XElement> globalDbs = VendorXml.DescendantsAndSelf(root, "SW.Blocks.GlobalDB");
            foreach (XElement globalDb in globalDbs)
            {
                ParseGlobalDb(result, globalDb, defaultUnit ?? string.Empty, tagPrefix ?? string.Empty, s7NtSyntax);
            }

            if (plcTags.Count == 0 && globalDbs.Count == 0)
            {
                throw new VendorPlcParseException(
                    "TIA XML content contains no <SW.Tags.PlcTag> or <SW.Blocks.GlobalDB> elements.");
            }

            return result;
        }

        private static string AttrOrDescendantText(XElement element, string[] attributeNames, string[] elementNames)
        {
            string attr = VendorXml.Attr(element, attributeNames);
            if (attr.Length > 0)
            {
                return attr;
            }

            // SimaticML AttributeList style: values as child elements.
            XElement attributeList = VendorXml.FirstChild(element, "AttributeList");
            if (attributeList != null)
            {
                foreach (string elementName in elementNames)
                {
                    string text = VendorXml.ChildText(attributeList, elementName);
                    if (text.Length > 0)
                    {
                        return text;
                    }
                }
            }

            foreach (string elementName in elementNames)
            {
                foreach (XElement descendant in VendorXml.Descendants(element, elementName))
                {
                    string text = (descendant.Value ?? string.Empty).Trim();
                    if (text.Length > 0)
                    {
                        return text;
                    }
                }
            }

            return string.Empty;
        }

        private static void ParsePlcTag(VendorParseResult result, XElement element, string defaultUnit, string tagPrefix, bool s7NtSyntax)
        {
            string name = AttrOrDescendantText(element, new[] { "Name" }, new[] { "Name" });
            if (string.IsNullOrWhiteSpace(name))
            {
                result.AddSkipped(
                    "(unnamed PlcTag)",
                    "missing_name",
                    "SW.Tags.PlcTag element has no Name attribute.",
                    "Siemens TIA XML");
                return;
            }

            name = name.Trim();
            string siemensType = AttrOrDescendantText(
                element,
                new[] { "DataTypeName", "Datatype", "DataType" },
                new[] { "DataTypeName", "Datatype", "DataType" });
            string citectType;
            if (!TryMapDataType(siemensType, out citectType))
            {
                result.AddSkipped(
                    name,
                    "unsupported_type",
                    "Siemens data type '" + siemensType + "' has no Citect type mapping.",
                    "Siemens TIA XML");
                return;
            }

            string logicalAddress = AttrOrDescendantText(
                element,
                new[] { "LogicalAddress" },
                new[] { "LogicalAddress" });

            string converted;
            if (!TryConvertAddress(logicalAddress, citectType, s7NtSyntax, out converted))
            {
                result.AddSkipped(
                    name,
                    "unsupported_address",
                    "Logical address '" + logicalAddress + "' could not be converted to Citect S7NT/S7TCP syntax.",
                    "Siemens TIA XML");
                return;
            }

            string comment = ExtractComment(element);
            string tagName = VendorPlcNaming.ApplyPrefix(tagPrefix, VendorPlcNaming.Sanitize(name));
            result.Rows.Add(VendorPlcNaming.MakeRow(tagName, citectType, defaultUnit, converted, comment));
        }

        private static void ParseGlobalDb(VendorParseResult result, XElement globalDb, string defaultUnit, string tagPrefix, bool s7NtSyntax)
        {
            int? dbNumber = ExtractDbNumber(globalDb);
            List<XElement> members = ExtractStaticMembers(globalDb);

            foreach (XElement member in members)
            {
                string name = VendorXml.Attr(member, "Name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    result.AddSkipped(
                        "(unnamed DB member)",
                        "missing_name",
                        "GlobalDB member has no Name attribute.",
                        "Siemens TIA XML");
                    continue;
                }

                name = name.Trim();

                if (!dbNumber.HasValue)
                {
                    result.AddSkipped(
                        name,
                        "missing_db_number",
                        "GlobalDB block number could not be determined; DB member addresses cannot be built.",
                        "Siemens TIA XML");
                    continue;
                }

                string siemensType = VendorXml.Attr(member, "Datatype", "DataType", "DataTypeName");
                string citectType;
                if (!TryMapDataType(siemensType, out citectType) || citectType == "STRING")
                {
                    result.AddSkipped(
                        name,
                        "unsupported_datatype",
                        "DB member data type '" + siemensType + "' is not a supported scalar DB layout type.",
                        "Siemens TIA XML");
                    continue;
                }

                string offsetRaw = ExtractOffset(member);
                if (string.IsNullOrWhiteSpace(offsetRaw))
                {
                    result.AddSkipped(
                        name,
                        "missing_offset",
                        "DB member has no explicit offset (optimized blocks require one); byte offsets are never guessed.",
                        "Siemens TIA XML");
                    continue;
                }

                string addr;
                string offsetError;
                if (!TryBuildDbAddress(dbNumber.Value, citectType, offsetRaw, s7NtSyntax, out addr, out offsetError))
                {
                    result.AddSkipped(
                        name,
                        "malformed_offset",
                        "Offset '" + offsetRaw.Trim() + "' " + offsetError,
                        "Siemens TIA XML");
                    continue;
                }

                string comment = ExtractComment(member);
                string tagName = VendorPlcNaming.ApplyPrefix(tagPrefix, VendorPlcNaming.Sanitize(name));
                result.Rows.Add(VendorPlcNaming.MakeRow(tagName, citectType, defaultUnit, addr, comment));
            }
        }

        private static int? ExtractDbNumber(XElement globalDb)
        {
            string attr = VendorXml.Attr(globalDb, "Number");
            int parsed;
            if (attr.Length > 0 && int.TryParse(attr, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                return parsed;
            }

            XElement attributeList = VendorXml.FirstChild(globalDb, "AttributeList");
            if (attributeList != null)
            {
                string text = VendorXml.ChildText(attributeList, "Number");
                if (text.Length > 0 && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                {
                    return parsed;
                }
            }

            foreach (XElement descendant in globalDb.Descendants())
            {
                if (string.Equals(descendant.Name.LocalName, "Number", StringComparison.OrdinalIgnoreCase))
                {
                    string text = (descendant.Value ?? string.Empty).Trim();
                    if (text.Length > 0 && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    {
                        return parsed;
                    }
                }
            }

            return null;
        }

        private static List<XElement> ExtractStaticMembers(XElement globalDb)
        {
            List<XElement> members = new List<XElement>();
            bool foundStaticSection = false;
            foreach (XElement section in VendorXml.Descendants(globalDb, "Section"))
            {
                string sectionName = VendorXml.Attr(section, "Name");
                if (!string.Equals(sectionName, "Static", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foundStaticSection = true;
                members.AddRange(VendorXml.Children(section, "Member"));
            }

            if (!foundStaticSection)
            {
                foreach (XElement candidate in VendorXml.Descendants(globalDb, "Member"))
                {
                    if (!HasMemberAncestor(candidate))
                    {
                        members.Add(candidate);
                    }
                }
            }

            return members;
        }

        private static bool HasMemberAncestor(XElement element)
        {
            XElement current = element.Parent;
            while (current != null)
            {
                if (string.Equals(current.Name.LocalName, "Member", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                current = current.Parent;
            }

            return false;
        }

        private static string ExtractOffset(XElement member)
        {
            string offset = string.Empty;
            XElement attributeList = VendorXml.FirstChild(member, "AttributeList");
            if (attributeList != null)
            {
                offset = VendorXml.ChildText(attributeList, "Offset");
                if (offset.Length == 0)
                {
                    offset = VendorXml.Attr(member, "Offset");
                }

                // SimaticML split form: <Offset>byte</Offset><BitOffset>bit</BitOffset>
                string bitOffset = VendorXml.ChildText(attributeList, "BitOffset");
                if (offset.Length > 0 && bitOffset.Length > 0 && offset.IndexOf('.') < 0)
                {
                    return offset + "." + bitOffset;
                }

                if (offset.Length > 0)
                {
                    return offset;
                }
            }

            if (offset.Length == 0)
            {
                offset = VendorXml.Attr(member, "Offset");
            }

            if (offset.Length > 0)
            {
                return offset;
            }

            string direct = VendorXml.ChildText(member, "Offset");
            if (direct.Length > 0)
            {
                return direct;
            }

            foreach (XElement list in VendorXml.Descendants(member, "AttributeList"))
            {
                string text = VendorXml.ChildText(list, "Offset");
                if (text.Length > 0)
                {
                    string bitOffset = VendorXml.ChildText(list, "BitOffset");
                    if (bitOffset.Length > 0 && text.IndexOf('.') < 0)
                    {
                        return text + "." + bitOffset;
                    }

                    return text;
                }
            }

            return string.Empty;
        }

        private static bool TryBuildDbAddress(int dbNumber, string citectType, string offsetRaw, bool s7NtSyntax, out string addr, out string error)
        {
            addr = null;
            error = null;
            string raw = (offsetRaw ?? string.Empty).Trim();
            string[] parts = raw.Split('.');
            if (parts.Length > 2)
            {
                error = "is not a byte[.bit] offset.";
                return false;
            }

            int byteOffset;
            if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byteOffset) || byteOffset < 0)
            {
                error = "byte part '" + parts[0].Trim() + "' is not a non-negative integer.";
                return false;
            }

            int bitOffset = 0;
            if (parts.Length == 2)
            {
                if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out bitOffset)
                    || bitOffset < 0 || bitOffset > 7)
                {
                    error = "bit part '" + parts[1].Trim() + "' is not an integer in 0..7.";
                    return false;
                }
            }

            string db = "DB" + dbNumber.ToString(CultureInfo.InvariantCulture) + ",";
            if (citectType == "DIGITAL")
            {
                addr = db + (s7NtSyntax ? string.Empty : "X")
                    + byteOffset.ToString(CultureInfo.InvariantCulture) + "." + bitOffset.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (bitOffset != 0 && citectType != "DIGITAL")
            {
                // A non-zero bit offset on a word/dword member is not a byte-aligned DB layout.
                error = "has a non-zero bit part for a non-Bool member.";
                return false;
            }

            if (s7NtSyntax)
            {
                // S7NT locked form: DB<db>,<byte> carries INT/REAL/etc. in the
                // Citect TYPE - never a DB10,INT2 / DB10,REAL4 type suffix.
                addr = db + byteOffset.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (citectType == "BYTE")
            {
                addr = db + "B" + byteOffset.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (citectType == "INT")
            {
                addr = db + "INT" + byteOffset.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (citectType == "UINT")
            {
                addr = db + "W" + byteOffset.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (citectType == "LONG" || citectType == "ULONG")
            {
                addr = db + "D" + byteOffset.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (citectType == "REAL")
            {
                addr = db + "REAL" + byteOffset.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            error = "type '" + citectType + "' has no DB address form.";
            return false;
        }

        private static string ExtractComment(XElement owner)
        {
            if (owner == null)
            {
                return string.Empty;
            }

            XElement comment = VendorXml.FirstChild(owner, "Comment");
            if (comment == null)
            {
                List<XElement> nestedComments = VendorXml.Descendants(owner, "Comment");
                comment = nestedComments.Count > 0 ? nestedComments[0] : null;
            }

            if (comment != null)
            {
                string english = string.Empty;
                string first = string.Empty;
                foreach (XElement textElement in VendorXml.Descendants(comment, "Text"))
                {
                    string text = (textElement.Value ?? string.Empty).Trim();
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    if (first.Length == 0)
                    {
                        first = text;
                    }

                    string lang = string.Empty;
                    foreach (XAttribute attribute in textElement.Attributes())
                    {
                        if (string.Equals(attribute.Name.LocalName, "lang", StringComparison.OrdinalIgnoreCase))
                        {
                            lang = attribute.Value ?? string.Empty;
                            break;
                        }
                    }

                    if (lang.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                    {
                        english = text;
                        break;
                    }
                }

                if (english.Length > 0)
                {
                    return english;
                }

                if (first.Length > 0)
                {
                    return first;
                }

                string direct = (comment.Value ?? string.Empty).Trim();
                if (direct.Length > 0)
                {
                    return direct;
                }
            }

            string description = VendorXml.ChildText(owner, "Description");
            if (description.Length > 0)
            {
                return description;
            }

            return VendorXml.Attr(owner, "Description");
        }
    }
}
