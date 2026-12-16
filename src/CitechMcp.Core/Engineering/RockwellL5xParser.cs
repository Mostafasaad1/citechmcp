using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;

namespace CitechMcp.Core.Engineering
{
    /// <summary>
    /// Rockwell Studio 5000 / RSLogix 5000 <c>.L5X</c> parser for
    /// <c>import_io_list</c> (Issue #79): controller- and program-scoped tags,
    /// recursive UDT expansion with cycle detection, bounded 1D array
    /// flattening, <c>BIT</c> members resolved against their host member, and
    /// Rockwell-to-Citect type mapping. Unsupported or oversized shapes are
    /// reported as structured skipped rows instead of being silently dropped.
    /// Pure offline XML parsing; no file or Citect access.
    /// </summary>
    internal static class RockwellL5xParser
    {
        private const int MaxExpansionDepth = 32;
        private const int MaxTotalExpandedRows = 50000;

        private sealed class MemberDef
        {
            public string Name = string.Empty;
            public string DataType = string.Empty;
            public string DimensionsRaw = string.Empty;
            public bool DimensionsWasPlural;
            public bool Hidden;
            public bool IsAllZName;
            public string Description = string.Empty;
            public string Reference = string.Empty;
            public string BitNumber = string.Empty;
        }

        private sealed class DataTypeDef
        {
            public string Name = string.Empty;
            public readonly List<MemberDef> Members = new List<MemberDef>();
        }

        public static VendorParseResult Parse(string xml, string defaultUnit, string tagPrefix, int maxArrayElements)
        {
            XDocument document = VendorXml.LoadSecure(xml, "L5X");
            XElement root = document.Root;
            if (root == null || !string.Equals(root.Name.LocalName, "RSLogix5000Content", StringComparison.OrdinalIgnoreCase))
            {
                throw new VendorPlcParseException(
                    "L5X content must have an <RSLogix5000Content> root element; got root '"
                    + (root != null ? root.Name.LocalName : string.Empty) + "'.");
            }

            VendorParseResult result = new VendorParseResult { DetectedFormat = "l5x" };

            XElement controller = VendorXml.FirstChild(root, "Controller");
            if (controller == null)
            {
                List<XElement> controllers = VendorXml.Descendants(root, "Controller");
                controller = controllers.Count > 0 ? controllers[0] : null;
            }

            if (controller == null)
            {
                throw new VendorPlcParseException("L5X content contains no <Controller> element.");
            }

            Dictionary<string, DataTypeDef> dataTypes = ParseDataTypes(root);

            Context context = new Context
            {
                DataTypes = dataTypes,
                DefaultUnit = defaultUnit ?? string.Empty,
                TagPrefix = tagPrefix ?? string.Empty,
                MaxArrayElements = maxArrayElements,
                Result = result
            };

            // Controller-scoped tags: <Tags><Tag .../></Tags> directly under Controller.
            foreach (XElement tagsElement in VendorXml.Children(controller, "Tags"))
            {
                foreach (XElement tag in VendorXml.Children(tagsElement, "Tag"))
                {
                    ExpandTag(context, tag, null);
                }
            }

            // Program-scoped tags: <Programs><Program Name="..."><Tags>...
            foreach (XElement programsElement in VendorXml.Children(controller, "Programs"))
            {
                foreach (XElement program in VendorXml.Children(programsElement, "Program"))
                {
                    string programName = VendorXml.Attr(program, "Name");
                    if (string.IsNullOrWhiteSpace(programName))
                    {
                        continue;
                    }

                    foreach (XElement tagsElement in VendorXml.Children(program, "Tags"))
                    {
                        foreach (XElement tag in VendorXml.Children(tagsElement, "Tag"))
                        {
                            ExpandTag(context, tag, programName);
                        }
                    }
                }
            }

            return context.Result;
        }

        private sealed class Context
        {
            public Dictionary<string, DataTypeDef> DataTypes;
            public string DefaultUnit;
            public string TagPrefix;
            public int MaxArrayElements;
            public VendorParseResult Result;
            public bool RowCapWarned;
        }

        private static Dictionary<string, DataTypeDef> ParseDataTypes(XElement root)
        {
            Dictionary<string, DataTypeDef> map = new Dictionary<string, DataTypeDef>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement dataTypeElement in VendorXml.Descendants(root, "DataType"))
            {
                string name = VendorXml.Attr(dataTypeElement, "Name");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                DataTypeDef def = new DataTypeDef { Name = name.Trim() };
                XElement membersElement = VendorXml.FirstChild(dataTypeElement, "Members");
                if (membersElement != null)
                {
                    foreach (XElement memberElement in VendorXml.Children(membersElement, "Member"))
                    {
                        def.Members.Add(ParseMember(memberElement));
                    }
                }

                if (!map.ContainsKey(def.Name))
                {
                    map[def.Name] = def;
                }
            }

            return map;
        }

        private static MemberDef ParseMember(XElement memberElement)
        {
            MemberDef member = new MemberDef();
            member.Name = VendorXml.Attr(memberElement, "Name");
            member.DataType = VendorXml.Attr(memberElement, "Datatype", "DataType");
            string plural = VendorXml.Attr(memberElement, "Dimensions");
            string singular = VendorXml.Attr(memberElement, "Dimension");
            if (plural.Length > 0)
            {
                member.DimensionsRaw = plural;
                member.DimensionsWasPlural = true;
            }
            else
            {
                member.DimensionsRaw = singular;
                member.DimensionsWasPlural = false;
            }

            string hidden = VendorXml.Attr(memberElement, "Hidden");
            member.Hidden =
                string.Equals(hidden, "true", StringComparison.OrdinalIgnoreCase)
                || hidden == "1";
            member.IsAllZName = IsAllZBackingName(member.Name);
            member.Description = VendorXml.ChildText(memberElement, "Description");
            if (member.Description.Length == 0)
            {
                member.Description = VendorXml.Attr(memberElement, "Description");
            }
            member.Reference = VendorXml.Attr(memberElement, "Reference");
            member.BitNumber = VendorXml.Attr(memberElement, "BitNumber", "Bitnumber", "Bit");
            return member;
        }

        private static bool IsAllZBackingName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length < 8)
            {
                return false;
            }

            foreach (char c in name)
            {
                if (c != 'Z' && c != 'z')
                {
                    return false;
                }
            }

            return true;
        }

        private static void ExpandTag(Context context, XElement tagElement, string programName)
        {
            string tagName = VendorXml.Attr(tagElement, "Name");
            if (string.IsNullOrWhiteSpace(tagName))
            {
                return;
            }

            tagName = tagName.Trim();
            string dataType = VendorXml.Attr(tagElement, "Datatype", "DataType");
            string plural = VendorXml.Attr(tagElement, "Dimensions");
            string singular = VendorXml.Attr(tagElement, "Dimension");
            string dimensionsRaw = plural.Length > 0 ? plural : singular;
            bool dimensionsWasPlural = plural.Length > 0;
            string description = VendorXml.ChildText(tagElement, "Description");
            if (description.Length == 0)
            {
                description = VendorXml.Attr(tagElement, "Description");
            }

            string addrPath;
            string namePath;
            if (programName != null)
            {
                addrPath = "Program:" + programName + "." + tagName;
                namePath = programName + "." + tagName;
            }
            else
            {
                addrPath = tagName;
                namePath = tagName;
            }

            List<string> stack = new List<string>();
            Expand(
                context,
                addrPath,
                namePath,
                dataType,
                dimensionsRaw,
                dimensionsWasPlural,
                description,
                stack,
                siblings: null);
        }

        private static void Expand(
            Context context,
            string addrPath,
            string namePath,
            string dataType,
            string dimensionsRaw,
            bool dimensionsWasPlural,
            string inheritedDescription,
            List<string> stack,
            List<MemberDef> siblings)
        {
            if (context.Result.Rows.Count >= MaxTotalExpandedRows)
            {
                if (!context.RowCapWarned)
                {
                    context.RowCapWarned = true;
                    context.Result.AddSkipped(
                        addrPath,
                        "max_expanded_rows_exceeded",
                        "L5X expansion exceeded the maximum total row cap (" + MaxTotalExpandedRows + "); remaining members were skipped.",
                        "Rockwell L5X");
                }

                return;
            }

            string type = (dataType ?? string.Empty).Trim();

            // BIT members need sibling context to resolve their host member.
            if (string.Equals(type, "BIT", StringComparison.OrdinalIgnoreCase))
            {
                ExpandBitMember(context, addrPath, namePath, inheritedDescription, siblings);
                return;
            }

            int? arrayLength;
            string dimensionKind;
            if (!TryParseDimensions(dimensionsRaw, dimensionsWasPlural, out arrayLength, out dimensionKind))
            {
                context.Result.AddSkipped(
                    addrPath,
                    "unsupported_dimensions",
                    "Dimensions value '" + (dimensionsRaw ?? string.Empty).Trim() + "' could not be parsed.",
                    "Rockwell L5X");
                return;
            }

            if (dimensionKind == "multi")
            {
                context.Result.AddSkipped(
                    addrPath,
                    "multi_dimensional_array",
                    "Multi-dimensional array (Dimensions=\"" + dimensionsRaw.Trim() + "\") cannot be flattened deterministically.",
                    "Rockwell L5X");
                return;
            }

            if (arrayLength.HasValue)
            {
                int count = arrayLength.Value;
                if (count > context.MaxArrayElements)
                {
                    context.Result.AddSkipped(
                        addrPath,
                        "array_too_large",
                        "Array length " + count + " exceeds max_array_elements (" + context.MaxArrayElements + ").",
                        "Rockwell L5X");
                    return;
                }

                for (int i = 0; i < count; i++)
                {
                    string elementAddr = addrPath + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                    string elementName = namePath + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                    Expand(context, elementAddr, elementName, type, null, false, inheritedDescription, stack, siblings);
                }

                return;
            }

            string citectType;
            if (TryMapScalar(type, out citectType))
            {
                string tagName = VendorPlcNaming.Sanitize(namePath);
                tagName = VendorPlcNaming.ApplyPrefix(context.TagPrefix, tagName);
                context.Result.Rows.Add(VendorPlcNaming.MakeRow(
                    tagName, citectType, context.DefaultUnit, addrPath, inheritedDescription));
                return;
            }

            DataTypeDef udt;
            if (context.DataTypes.TryGetValue(type, out udt))
            {
                if (ContainsIgnoreCase(stack, type))
                {
                    context.Result.AddSkipped(
                        addrPath,
                        "udt_cycle",
                        "User-defined type '" + type + "' recursively contains itself ("
                        + string.Join(" -> ", stack.ToArray()) + " -> " + type + "); expansion stopped to avoid a cycle.",
                        "Rockwell L5X");
                    return;
                }

                if (stack.Count >= MaxExpansionDepth)
                {
                    context.Result.AddSkipped(
                        addrPath,
                        "udt_cycle",
                        "User-defined type expansion exceeded the maximum depth (" + MaxExpansionDepth + ") at type '" + type + "'.",
                        "Rockwell L5X");
                    return;
                }

                stack.Add(udt.Name);
                try
                {
                    foreach (MemberDef member in udt.Members)
                    {
                        if (member.Hidden || member.IsAllZName)
                        {
                            // Hidden bit-backing store members (ZZZZ...) are not tags.
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(member.Name))
                        {
                            continue;
                        }

                        string memberDescription = !string.IsNullOrWhiteSpace(member.Description)
                            ? member.Description
                            : inheritedDescription;
                        string memberAddr = addrPath + "." + member.Name.Trim();
                        string memberName = namePath + "." + member.Name.Trim();

                        if (string.Equals((member.DataType ?? string.Empty).Trim(), "BIT", StringComparison.OrdinalIgnoreCase))
                        {
                            ExpandBitMember(context, memberAddr, memberName, memberDescription, udt.Members, member);
                            continue;
                        }

                        Expand(
                            context,
                            memberAddr,
                            memberName,
                            member.DataType,
                            member.DimensionsRaw,
                            member.DimensionsWasPlural,
                            memberDescription,
                            stack,
                            udt.Members);
                    }
                }
                finally
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                return;
            }

            context.Result.AddSkipped(
                addrPath,
                "unsupported_type",
                "Rockwell data type '" + type + "' is not a supported scalar or a user-defined type in <DataTypes>.",
                "Rockwell L5X");
        }

        private static void ExpandBitMember(
            Context context,
            string addrPath,
            string namePath,
            string description,
            List<MemberDef> siblings)
        {
            ExpandBitMember(context, addrPath, namePath, description, siblings, null);
        }

        private static void ExpandBitMember(
            Context context,
            string addrPath,
            string namePath,
            string description,
            List<MemberDef> siblings,
            MemberDef bitMember)
        {
            if (string.IsNullOrWhiteSpace(description) && bitMember != null)
            {
                description = bitMember.Description;
            }

            string reference = bitMember != null ? (bitMember.Reference ?? string.Empty).Trim() : string.Empty;
            string bitNumber = bitMember != null ? (bitMember.BitNumber ?? string.Empty).Trim() : string.Empty;

            string addr = addrPath;
            if (reference.Length > 0 && siblings != null)
            {
                MemberDef host = null;
                foreach (MemberDef sibling in siblings)
                {
                    if (string.Equals((sibling.Name ?? string.Empty).Trim(), reference, StringComparison.OrdinalIgnoreCase))
                    {
                        host = sibling;
                        break;
                    }
                }

                if (host == null)
                {
                    context.Result.AddSkipped(
                        addrPath,
                        "unsupported_type",
                        "BIT member references host member '" + reference + "', which is not defined in the same data type.",
                        "Rockwell L5X");
                    return;
                }

                // Replace the trailing ".<BitMember>" segment with ".<Host>.<bit>".
                int lastDot = addrPath.LastIndexOf('.');
                string parent = lastDot >= 0 ? addrPath.Substring(0, lastDot) : addrPath;
                string hostName = (host.Name ?? string.Empty).Trim();
                if (bitNumber.Length > 0)
                {
                    addr = parent + "." + hostName + "." + bitNumber;
                }
                else
                {
                    addr = parent + "." + hostName;
                }
            }

            string tagName = VendorPlcNaming.Sanitize(namePath);
            tagName = VendorPlcNaming.ApplyPrefix(context.TagPrefix, tagName);
            context.Result.Rows.Add(VendorPlcNaming.MakeRow(
                tagName, "DIGITAL", context.DefaultUnit, addr, description));
        }

        private static bool ContainsIgnoreCase(List<string> list, string value)
        {
            foreach (string entry in list)
            {
                if (string.Equals(entry, value, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryMapScalar(string rockwellType, out string citectType)
        {
            citectType = null;
            string upper = (rockwellType ?? string.Empty).Trim().ToUpperInvariant();
            switch (upper)
            {
                case "BOOL":
                    citectType = "DIGITAL";
                    return true;
                case "SINT":
                case "INT":
                    citectType = "INT";
                    return true;
                case "DINT":
                    citectType = "LONG";
                    return true;
                case "REAL":
                    citectType = "REAL";
                    return true;
                case "STRING":
                    citectType = "STRING";
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Parses a Dimensions value. Returns kind "scalar", "array", or
        /// "multi". Plural <c>Dimensions="N"</c> means N elements (N=0 is
        /// scalar); singular <c>Dimension</c> uses the real-export convention
        /// where 0/1 mean scalar and N&gt;=2 means N elements.
        /// </summary>
        private static bool TryParseDimensions(
            string dimensionsRaw,
            bool wasPlural,
            out int? arrayLength,
            out string kind)
        {
            arrayLength = null;
            kind = "scalar";
            string raw = (dimensionsRaw ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                return true;
            }

            if (raw.IndexOf(',') >= 0)
            {
                kind = "multi";
                return true;
            }

            int count;
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out count))
            {
                return false;
            }

            if (count < 0)
            {
                return false;
            }

            if (count == 0)
            {
                return true;
            }

            if (!wasPlural && count == 1)
            {
                return true;
            }

            kind = "array";
            arrayLength = count;
            return true;
        }
    }
}
