using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Topology
{
    /// <summary>
    /// Domain tables addressable by the generic table tools. The eight
    /// <b>Topology</b> tables (Cluster, Computer, Board, Port, IO Device,
    /// Alarm/Trend/Report Server) are writable; Variable Tags, Equipment,
    /// the Alarm subtype tables (digalm/anaalm/advalm) and Alarm Categories
    /// (category.DBF; V2 ticket #20, identities TAG/CATEGORY frozen from
    /// the captured Example fixture), and IO Server (SCANNER — the compiler's IO-servers table, ensured by
    /// <c>provision_standalone_topology</c> since ticket #17 Phase P live
    /// W1037/E2100 evidence) are schema-only here (describe_table) and get
    /// specialized handling in their provisioning tools. Trends
    /// (Trend.dbf; V2 ticket #22, identity NAME frozen from the captured
    /// Example fixture) and Project Parameters (param.dbf; V3 ticket #36,
    /// identity (SECTION, NAME) frozen from the captured Example fixture)
    /// likewise get specialized domain tools. Identity keys are
    /// the frozen per-table contracts researched from the Citect Example
    /// fixture (see tests\CitechMcp.Tests\Fixtures\minimal-project\MANIFEST.txt).
    /// </summary>
    public enum DomainTable
    {
        Cluster,
        Computer,
        Board,
        Port,
        IoDevice,
        AlarmServer,
        TrendServer,
        ReportServer,
        VariableTags,
        Equipment,
        Scanner,
        DigitalAlarm,
        AnalogAlarm,
        AdvancedAlarm,
        AlarmCategory,
        Trend,
        Parameter
    }

    /// <summary>Static catalog entry for one <see cref="DomainTable"/>.</summary>
    public sealed class DomainTableDefinition
    {
        public DomainTableDefinition(DomainTable table, string wireName, string dbfFileStem, string[] identityKeyFields, bool isTopology)
        {
            Table = table;
            WireName = wireName;
            DbfFileStem = dbfFileStem;
            IdentityKeyFields = identityKeyFields;
            IsTopology = isTopology;
        }

        public DomainTable Table { get; }

        /// <summary>Canonical snake_case domain name returned in tool output.</summary>
        public string WireName { get; }

        /// <summary>Lower-case DBF file stem (without extension) as shipped by Citect.</summary>
        public string DbfFileStem { get; }

        /// <summary>Canonical lower-case DBF file name used when the on-disk casing is unknown.</summary>
        public string CanonicalDbfFileName
        {
            get { return DbfFileStem + ".dbf"; }
        }

        /// <summary>
        /// Frozen identity-key field names (canonical header casing). Matching
        /// is case-insensitive; caller casing is stored on write for key fields.
        /// </summary>
        public IReadOnlyList<string> IdentityKeyFields { get; }

        public bool IsTopology { get; }
    }

    /// <summary>Frozen domain-table catalog for this ticket.</summary>
    public static class DomainTableCatalog
    {
        private static readonly DomainTableDefinition[] Definitions =
        {
            new DomainTableDefinition(DomainTable.Cluster, "cluster", "cluster", new[] { "NAME" }, true),
            new DomainTableDefinition(DomainTable.Computer, "computer", "computer", new[] { "NAME" }, true),
            new DomainTableDefinition(DomainTable.Board, "board", "boards", new[] { "SERVER", "NAME" }, true),
            new DomainTableDefinition(DomainTable.Port, "port", "ports", new[] { "SERVER", "NAME" }, true),
            new DomainTableDefinition(DomainTable.IoDevice, "io_device", "units", new[] { "SERVER", "NAME" }, true),
            new DomainTableDefinition(DomainTable.AlarmServer, "alarm_server", "almsrv", new[] { "NAME" }, true),
            new DomainTableDefinition(DomainTable.TrendServer, "trend_server", "trnsrv", new[] { "NAME" }, true),
            new DomainTableDefinition(DomainTable.ReportServer, "report_server", "repsrv", new[] { "NAME" }, true),
            new DomainTableDefinition(DomainTable.VariableTags, "variable_tags", "variable", new[] { "NAME" }, false),
            new DomainTableDefinition(DomainTable.Equipment, "equipment", "equip", new[] { "NAME" }, false),
            new DomainTableDefinition(DomainTable.Scanner, "io_server", "scanner", new[] { "NAME" }, false),
            new DomainTableDefinition(DomainTable.DigitalAlarm, "digital_alarm", "digalm", new[] { "TAG" }, false),
            new DomainTableDefinition(DomainTable.AnalogAlarm, "analog_alarm", "anaalm", new[] { "TAG" }, false),
            new DomainTableDefinition(DomainTable.AdvancedAlarm, "advanced_alarm", "advalm", new[] { "TAG" }, false),
            new DomainTableDefinition(DomainTable.AlarmCategory, "alarm_category", "category", new[] { "CATEGORY" }, false),
            new DomainTableDefinition(DomainTable.Trend, "trend", "trend", new[] { "NAME" }, false),
            new DomainTableDefinition(DomainTable.Parameter, "parameter", "param", new[] { "SECTION", "NAME" }, false)
        };

        private static readonly Dictionary<string, DomainTable> Aliases = BuildAliases();

        public static IReadOnlyList<DomainTableDefinition> All
        {
            get { return Definitions; }
        }

        public static DomainTableDefinition Get(DomainTable table)
        {
            foreach (DomainTableDefinition definition in Definitions)
            {
                if (definition.Table == table)
                {
                    return definition;
                }
            }

            throw new ArgumentOutOfRangeException(nameof(table), table, "Unknown domain table.");
        }

        /// <summary>
        /// Parses a caller-supplied table name case-insensitively. Accepts the
        /// canonical wire names plus the DBF stems and a few obvious plurals.
        /// </summary>
        public static bool TryParse(string value, out DomainTable table)
        {
            table = DomainTable.Cluster;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return Aliases.TryGetValue(value.Trim(), out table);
        }

        public static List<string> TopologyWireNames()
        {
            List<string> names = new List<string>();
            foreach (DomainTableDefinition definition in Definitions)
            {
                if (definition.IsTopology)
                {
                    names.Add(definition.WireName);
                }
            }

            return names;
        }

        public static List<string> AllWireNames()
        {
            List<string> names = new List<string>();
            foreach (DomainTableDefinition definition in Definitions)
            {
                names.Add(definition.WireName);
            }

            return names;
        }

        private static Dictionary<string, DomainTable> BuildAliases()
        {
            Dictionary<string, DomainTable> aliases = new Dictionary<string, DomainTable>(StringComparer.OrdinalIgnoreCase);
            Add(aliases, DomainTable.Cluster, "cluster", "clusters");
            Add(aliases, DomainTable.Computer, "computer", "computers");
            Add(aliases, DomainTable.Board, "board", "boards");
            Add(aliases, DomainTable.Port, "port", "ports");
            Add(aliases, DomainTable.IoDevice, "io_device", "io-device", "iodevice", "io device", "unit", "units", "device", "devices");
            Add(aliases, DomainTable.AlarmServer, "alarm_server", "alarmserver", "alarm server", "almsrv");
            Add(aliases, DomainTable.TrendServer, "trend_server", "trendserver", "trend server", "trnsrv");
            Add(aliases, DomainTable.ReportServer, "report_server", "reportserver", "report server", "repsrv");
            Add(aliases, DomainTable.VariableTags, "variable_tags", "variabletag", "variable_tag", "variable", "variabletags", "tags", "tag");
            Add(aliases, DomainTable.Equipment, "equipment", "equip");
            Add(aliases, DomainTable.Scanner, "io_server", "ioserver", "io server", "scanner");
            Add(aliases, DomainTable.DigitalAlarm, "digital_alarm", "digitalalarm", "digital alarm", "digalm");
            Add(aliases, DomainTable.AnalogAlarm, "analog_alarm", "analogalarm", "analog alarm", "anaalm");
            Add(aliases, DomainTable.AdvancedAlarm, "advanced_alarm", "advancedalarm", "advanced alarm", "advalm");
            Add(aliases, DomainTable.AlarmCategory, "alarm_category", "alarmcategory", "alarm category", "category", "categories");
            Add(aliases, DomainTable.Trend, "trend", "trends", "trend_tag", "trend_tags", "trendtag");
            Add(aliases, DomainTable.Parameter, "parameter", "parameters", "param", "params", "project_parameter", "project_parameters");
            foreach (DomainTableDefinition definition in Definitions)
            {
                aliases[definition.DbfFileStem] = definition.Table;
            }

            return aliases;
        }

        private static void Add(Dictionary<string, DomainTable> aliases, DomainTable table, params string[] names)
        {
            foreach (string name in names)
            {
                aliases[name] = table;
            }
        }
    }
}
