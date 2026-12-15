using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace CitechMcp.Core.Topology
{
    /// <summary>
    /// Pure offline, deterministic, non-blocking protocol address validator
    /// (Issue #81, ADR-0025 Track 1). Inspects one
    /// <c>(PROTOCOL, ADDR, TYPE)</c> triple and returns structured warning
    /// messages for addresses that clearly do not match the known protocol
    /// syntax. It never throws and never blocks a DBF write (ADR-0004): call
    /// sites surface the messages as non-blocking <c>warnings[]</c> entries
    /// (<c>bulk_upsert_variable_tags</c>, <c>import_io_list</c>) or as
    /// <c>protocol_address_warning</c> findings (<c>audit_project</c>).
    /// Unknown/blank protocols and the permissive <c>GENERIC</c> memory
    /// protocol always produce zero warnings, so existing memory/OPC tags
    /// (<c>Mem1</c>, <c>D1</c>, <c>R1</c>, ...) are never flagged.
    /// </summary>
    public static class ProtocolAddressValidator
    {
        private static readonly Regex ModbusCore = new Regex(
            @"^([0134])(\d{4,5})(?:([./])(\d{1,2}))?(?::?([A-Za-z][A-Za-z0-9]*))?$",
            RegexOptions.CultureInvariant);

        private static readonly Regex OpcUaNodeId = new Regex(
            @"^(ns=\d+;)?(s|i|g|b)=(\S.*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex S7NtDbTypeSuffix = new Regex(
            @"^DB\d+,(INT|REAL|DINT|WORD|DWORD|BYTE|STRING|X|B|W|D)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex S7NtDb = new Regex(
            @"^DB\d+,\d+(?:\.([0-7]))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex S7NtAreaBit = new Regex(
            @"^[IQM]\d+\.([0-7])$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex S7NtAreaSized = new Regex(
            @"^[IQM][BWD]\d+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex S7NtAreaPlain = new Regex(
            @"^([IQM]|T|C)\d+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex AbTcpFile = new Regex(
            @"^[NBF]\d+:\d+(?:/\d+)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex AbTcpIo = new Regex(
            @"^[IO]:\d+(?:\.\d+)?(?:/\d+)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex AbTcpStatus = new Regex(
            @"^S:\d+(?:/\d+)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex AbTcpTimerCounter = new Regex(
            @"^(T\d+:\d+\.(ACC|PRE|DN|EN|TT)|C\d+:\d+\.(ACC|PRE|DN|CU|CD))$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex AbTcpString = new Regex(
            @"^ST\d+:\d+$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex DnpPoint = new Regex(
            @"^(BI|BO|AI|AO|FC|IIN|OS|C)\d+(?:\.[A-Za-z0-9_][A-Za-z0-9_.]*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex SnmpIndexed = new Regex(
            @"^(N|R|DA)(\d+)(?:\.(\d+))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex SnmpOid = new Regex(
            @"^\d+(?:\.\d+)+$",
            RegexOptions.CultureInvariant);

        /// <summary>
        /// True for the Siemens S7NT protocol family (<c>S7NT</c>,
        /// <c>S7NT300</c>, <c>S7NT400</c>, <c>S7NTSP</c>) whose DB address
        /// syntax is the Phase-0-locked <c>DB&lt;db&gt;,&lt;byte&gt;[.&lt;bit&gt;]</c> form.
        /// </summary>
        public static bool IsS7NtProtocol(string protocol)
        {
            string normalized = NormalizeProtocol(protocol);
            return normalized == "S7NT"
                || normalized == "S7NT300"
                || normalized == "S7NT400"
                || normalized == "S7NTSP"
                || normalized.StartsWith("S7NT", StringComparison.Ordinal);
        }

        /// <summary>
        /// Validates one address against its protocol (and Citect tag type
        /// where the type matters, currently Modbus <c>DIGITAL</c>/<c>REAL</c>).
        /// Returns zero or more warning messages; never throws.
        /// </summary>
        public static IReadOnlyList<string> Validate(string protocol, string address, string tagType)
        {
            List<string> warnings = new List<string>();
            string normalizedProtocol = NormalizeProtocol(protocol);
            string addr = (address ?? string.Empty).Trim();
            string type = (tagType ?? string.Empty).Trim().ToUpperInvariant();

            if (normalizedProtocol.Length == 0)
            {
                return warnings;
            }

            if (IsS7NtProtocol(normalizedProtocol))
            {
                ValidateS7Nt(normalizedProtocol, addr, warnings);
                return warnings;
            }

            if (normalizedProtocol.StartsWith("MODNET", StringComparison.Ordinal))
            {
                ValidateModbus(normalizedProtocol, addr, type, warnings);
                return warnings;
            }

            if (normalizedProtocol == "OPCUA")
            {
                ValidateOpcUa(addr, warnings);
                return warnings;
            }

            if (normalizedProtocol == "S7TCP")
            {
                ValidateS7Tcp(addr, warnings);
                return warnings;
            }

            if (normalizedProtocol == "ABCLX")
            {
                ValidateAbClx(addr, warnings);
                return warnings;
            }

            if (normalizedProtocol.StartsWith("ABTCP", StringComparison.Ordinal))
            {
                ValidateAbTcp(normalizedProtocol, addr, warnings);
                return warnings;
            }

            if (normalizedProtocol == "DNPR")
            {
                ValidateDnp(addr, warnings);
                return warnings;
            }

            if (normalizedProtocol == "SNMPII")
            {
                ValidateSnmp(addr, warnings);
                return warnings;
            }

            if (normalizedProtocol == "OFSOPC"
                || (normalizedProtocol.StartsWith("OPC", StringComparison.Ordinal) && normalizedProtocol != "OPCUA"))
            {
                if (addr.Length == 0)
                {
                    warnings.Add("Address for protocol '" + normalizedProtocol + "' is blank; OPC tags normally carry a server item/tag address - supply a non-empty address or confirm the device is a deliberate memory emulation.");
                }

                return warnings;
            }

            // GENERIC (memory/disk) and every unknown/third-party protocol:
            // permissive by design so existing tags never produce spurious
            // warnings.
            return warnings;
        }

        private static string NormalizeProtocol(string protocol)
        {
            return (protocol ?? string.Empty).Trim().ToUpperInvariant();
        }

        private static void ValidateModbus(string protocol, string addr, string type, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for Modbus protocol '" + protocol + "' is blank; expected a Modbus register address such as '40001', '00001.1' or '30001'.");
                return;
            }

            Match match = ModbusCore.Match(addr);
            if (!match.Success)
            {
                warnings.Add("Address '" + addr + "' does not look like a Modbus register address for protocol '" + protocol
                    + "'; expected 0xxxx/1xxxx/3xxxx/4xxxx with an optional bit suffix (.0-.15 or /0-/15) and optional string/float modifier.");
                return;
            }

            string area = match.Groups[1].Value;
            bool hasBitSuffix = match.Groups[3].Success;
            if (hasBitSuffix)
            {
                int bit;
                if (int.TryParse(match.Groups[4].Value, out bit) && bit > 15)
                {
                    warnings.Add("Address '" + addr + "' has Modbus bit suffix '" + match.Groups[4].Value
                        + "'; Modbus bit suffixes are in the range 0-15.");
                }
            }

            if (string.Equals(type, "DIGITAL", StringComparison.Ordinal)
                && (area == "3" || area == "4")
                && !hasBitSuffix)
            {
                warnings.Add("DIGITAL tag address '" + addr + "' maps to a Modbus holding/input register ("
                    + area + "xxxx) without a bit suffix; DIGITAL tags on 3xxxx/4xxxx registers need a .0-.15 (or /0-/15) bit suffix, or use a coil/discrete address (0xxxx/1xxxx).");
            }

            if (string.Equals(type, "REAL", StringComparison.Ordinal)
                && (area == "0" || area == "1"))
            {
                warnings.Add("REAL tag address '" + addr + "' maps to a Modbus coil/discrete input (" + area
                    + "xxxx); REAL values live in holding/input registers (3xxxx/4xxxx).");
            }
        }

        private static void ValidateOpcUa(string addr, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for protocol 'OPCUA' is blank; expected an OPC UA NodeId such as 'ns=2;s=MyTag' or 'i=1234'.");
                return;
            }

            Match match = OpcUaNodeId.Match(addr);
            if (!match.Success || match.Groups[3].Value.Trim().Length == 0)
            {
                warnings.Add("Address '" + addr + "' does not look like an OPC UA NodeId; expected 'ns=<number>;(s|i|g|b)=<value>' or '(s|i|g|b)=<value>' (for example 'ns=2;s=MyTag').");
            }
        }

        private static void ValidateS7Nt(string protocol, string addr, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for protocol '" + protocol + "' is blank; expected a Siemens address such as 'DB10,2', 'DB10,0.0', 'I0.0' or 'MW20'.");
                return;
            }

            string candidate = addr.StartsWith("%", StringComparison.Ordinal) ? addr.Substring(1) : addr;

            Match suffix = S7NtDbTypeSuffix.Match(candidate);
            if (suffix.Success)
            {
                warnings.Add("Address '" + addr + "' uses a type-suffix DB form on protocol '" + protocol
                    + "'; Citect S7NT uses DB<db>,<byte>[.<bit>] without a type suffix (E2014 'Bad IO Device variable' at compile) - rewrite '" + addr
                    + "' as DB<db>,<byte>[.<bit>] (for example 'DB10,2' or 'DB10,0.0'). The type-suffix form is only valid on S7TCP.");
                return;
            }

            if (S7NtDb.IsMatch(candidate) || S7NtAreaBit.IsMatch(candidate) || S7NtAreaSized.IsMatch(candidate) || S7NtAreaPlain.IsMatch(candidate))
            {
                return;
            }

            warnings.Add("Address '" + addr + "' does not look like a Siemens S7NT address for protocol '" + protocol
                + "'; expected DB<db>,<byte>[.<bit>] (for example 'DB10,2', 'DB10,0.0'), I/Q/M bit or sized forms ('I0.0', 'IB1', 'IW2', 'ID4', 'MW20'), or 'T<n>'/'C<n>'.");
        }

        private static void ValidateS7Tcp(string addr, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for protocol 'S7TCP' is blank; expected a Siemens address such as 'DB1,REAL0', 'DB10,X0.0', 'DB1,2', 'M0.0' or 'MW20'.");
                return;
            }

            bool hasWhitespace = false;
            foreach (char c in addr)
            {
                if (char.IsWhiteSpace(c))
                {
                    hasWhitespace = true;
                    break;
                }
            }

            if (hasWhitespace || addr.IndexOf(';') >= 0 || addr.IndexOf('=') >= 0)
            {
                warnings.Add("Address '" + addr + "' does not look like a Siemens S7TCP address; expected forms such as 'DB1,REAL0', 'DB10,X0.0', 'DB1,2', 'M0.0' or 'MW20' (no whitespace or OPC UA 'ns=...;s=...' syntax).");
            }
        }

        private static void ValidateAbClx(string addr, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for protocol 'ABCLX' is blank; expected a ControlLogix tag path such as 'MyTag' or 'Program:Main.Valve[0].Cmd'.");
                return;
            }

            foreach (char c in addr)
            {
                if (char.IsWhiteSpace(c))
                {
                    warnings.Add("Address '" + addr + "' contains whitespace; ABCLX addresses are free-form tag paths without whitespace (for example 'Program:Main.Valve[0].Cmd').");
                    return;
                }

                if (";=\\\"'/*+(){}<>!?@#$%^&|~`".IndexOf(c) >= 0)
                {
                    warnings.Add("Address '" + addr + "' contains illegal character '" + c + "'; ABCLX addresses are free-form tag paths (letters, digits, '_', '.', ':', '[', ']' and ',').");
                    return;
                }
            }
        }

        private static void ValidateAbTcp(string protocol, string addr, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for protocol '" + protocol + "' is blank; expected an SLC/PLC-5 file address such as 'N7:0', 'B3:0/0' or 'F8:0'.");
                return;
            }

            if (AbTcpFile.IsMatch(addr) || AbTcpIo.IsMatch(addr) || AbTcpStatus.IsMatch(addr)
                || AbTcpTimerCounter.IsMatch(addr) || AbTcpString.IsMatch(addr))
            {
                return;
            }

            warnings.Add("Address '" + addr + "' does not look like an SLC/PLC-5 file address for protocol '" + protocol
                + "'; expected forms such as 'N<file>:<elem>[/<bit>]', 'B<file>:<elem>[/<bit>]', 'F<file>:<elem>', 'I:<slot>[.<word>][/<bit>]', 'O:<slot>[.<word>][/<bit>]', 'S:<elem>[/<bit>]', 'T<file>:<elem>.(ACC|PRE|DN|EN|TT)', 'C<file>:<elem>.(ACC|PRE|DN|CU|CD)' or 'ST<file>:<elem>'.");
        }

        private static void ValidateDnp(string addr, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for protocol 'DNPR' is blank; expected a DNP3 point such as 'BI1.Val', 'AI1.Val.Float' or 'BO0.Trip'.");
                return;
            }

            if (!DnpPoint.IsMatch(addr))
            {
                warnings.Add("Address '" + addr + "' does not look like a DNP3 point for protocol 'DNPR'; expected a DNPR.DBF prefix shape (BI/BO/AI/AO/C/FC/IIN/OS followed by an index and optional field, for example 'BI1.Val', 'AI1.Val.Float', 'BO0.Trip').");
            }
        }

        private static void ValidateSnmp(string addr, List<string> warnings)
        {
            if (addr.Length == 0)
            {
                warnings.Add("Address for protocol 'SNMPII' is blank; expected an SNMPII form such as 'N100.1', 'R5.2', 'DA1.1' or a dotted OID '1.3.6...'.");
                return;
            }

            Match indexed = SnmpIndexed.Match(addr);
            if (indexed.Success)
            {
                if (indexed.Groups[3].Success)
                {
                    int tableIndex;
                    if (!int.TryParse(indexed.Groups[3].Value, out tableIndex) || tableIndex < 1 || tableIndex > 255)
                    {
                        warnings.Add("Address '" + addr + "' has SNMPII table index '" + indexed.Groups[3].Value
                            + "'; SNMPII table indexes are in the range 1-255 (for example 'N100.1').");
                    }
                }

                return;
            }

            if (SnmpOid.IsMatch(addr))
            {
                return;
            }

            warnings.Add("Address '" + addr + "' does not look like an SNMPII address; expected 'N<idx>[.<1-255>]', 'R<idx>[.<1-255>]', 'DA<idx>[.<1-255>]' or a dotted numeric OID such as '1.3.6.1...'.");
        }
    }
}
