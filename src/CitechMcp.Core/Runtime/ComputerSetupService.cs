using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Parameters;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Runtime
{
    /// <summary>
    /// Service behind <c>configure_computer_setup</c> (ticket #40,
    /// ADR-0018 as amended by the Phase-0 Spike A addendum): automates the
    /// machine-local <b>Computer Setup</b> sections of <c>Citect.ini</c> for
    /// a validated single-machine standalone <b>Topology</b>, replacing the
    /// manual Computer Setup Wizard clicks.
    ///
    /// Spike A locks implemented here:
    /// <list type="bullet">
    /// <item><b>Validation</b> (<c>validation_failed</c>, zero writes): the
    /// live <c>cluster.DBF</c> row count is not exactly 1; any live server
    /// row (<c>scanner</c>/<c>almsrv</c>/<c>trnsrv</c>/<c>repsrv</c>) has a
    /// Standby/Secondary <c>MODE</c>, a non-blank <c>CLUSTER</c> other than
    /// the single cluster, or a non-local <c>NETADDR</c>; or any live
    /// <c>computer</c> row has a non-local <c>DNSNAME</c>. Computer/scanner
    /// row counts never reject (starter projects legitimately ship two
    /// local rows of each); binding is by local <c>NETADDR</c> equivalence
    /// (blank, <c>localhost</c>, the machine name, loopback, or a local NIC
    /// address — case-insensitive).</item>
    /// <item><b>Exact INI keys</b>: <c>[General]MultiProcess=1</c>,
    /// <c>[LAN]TCPIP=0</c>, <c>[Server]AutoLoginMode=1</c>, the four
    /// <c>[CtEdit]</c> project keys, the seven <c>[Client]</c> keys, and one
    /// four-key section per live local server row
    /// (<c>[Alarm.&lt;Cluster&gt;.&lt;Name&gt;]</c>,
    /// <c>[IOServer.&lt;Cluster&gt;.&lt;Name&gt;]</c>,
    /// <c>[Trend.&lt;Cluster&gt;.&lt;Name&gt;]</c>,
    /// <c>[Report.&lt;Cluster&gt;.&lt;Name&gt;]</c>), with
    /// <c>StartupCode</c> derived from <c>param.DBF</c> across the own
    /// Project then its recursive Includes (own first, first live
    /// case-insensitive row wins; absent everywhere means empty).
    /// New sections append in Wizard order: Client, Alarm, IOServer(s),
    /// Trend, Report; existing sections update in place. <c>[CtApi]</c> and
    /// every unrelated section, key, comment, and line ending is preserved
    /// untouched.</item>
    /// <item><b><c>[Page]Startup</c> precedence</b>: <c>Citect.ini</c> wins
    /// over <c>param.dbf</c> at runtime, so the machine-local INI key is
    /// removed only when the <c>param.DBF</c> chain defines a non-empty
    /// <c>(Page, Startup)</c> value (and the INI currently has the key);
    /// otherwise any existing INI value is preserved exactly. The key is
    /// never written into <c>Citect.ini</c>.</item>
    /// </list>
    /// Guards run in the standard write order — <b>System Project</b> block,
    /// <b>Studio Lockout</b>, <b>Runtime Lockout</b>, then (live mode only)
    /// the per-Project write lock — followed by <c>MASTER.DBF</c>
    /// registration, topology validation, and <c>Citect.ini</c> resolution
    /// through the shared <see cref="ICitectIniStore"/> seam (honoring
    /// <c>--user-root</c> / <c>CITECHMCP_USER_ROOT</c> isolation: an isolated
    /// run only ever resolves its sibling <c>Config\citect.ini</c>, never the
    /// workstation's production registry INI). Live writes take an external
    /// <b>Snapshot Backup</b> first and swap atomically via the store,
    /// preserving a UTF-8 BOM byte-for-byte through
    /// <see cref="CitectIniCodec"/>; <c>dry_run: true</c> validates and
    /// returns the exact key-level diff with zero disk writes and zero
    /// backups.
    /// </summary>
    public sealed class ComputerSetupService
    {
        private const string MasterDbfFileName = "MASTER.DBF";

        private readonly ToolContext _context;

        public ComputerSetupService(ToolContext context)
        {
            _context = context;
        }

        /// <summary>
        /// Validates the standalone topology and (unless
        /// <c>dry_run</c>) surgically applies the Spike-A-verified
        /// <c>Citect.ini</c> keys. Returns
        /// <c>{project_name, dry_run, ini_path, cluster, servers,
        /// startup_page_from_param, changes, change_count, backups}</c>
        /// plus <c>operation_id</c> in live mode (null when the INI was
        /// already converged and nothing was rewritten).
        /// </summary>
        public ToolResult ConfigureComputerSetup(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            bool dryRun = TopologyToolArguments.GetBool(arguments, "dry_run", false);
            NetworkedOptions options = ParseNetworkedOptions(arguments, projectName);

            ProjectWriteLock writeLock = AcquireGuardsOrNull(projectName, takeLock: !dryRun);
            try
            {
                ResolvedProject resolved = ResolveProject(projectName);
                TopologySnapshot topology = options.IsNetworked
                    ? LoadAndValidateNetworkedTopology(resolved, options)
                    : LoadAndValidateTopology(resolved);
                string iniPath = ResolveIniPathOrThrow(resolved);
                byte[] originalBytes = ReadIniOrThrow(resolved, iniPath);
                string originalText = CitectIniCodec.DecodeIniBytes(originalBytes);

                ParameterService parameters = new ParameterService(_context);
                string startupPageValue;
                bool paramDefinesStartup =
                    parameters.TryResolveParameterValue(resolved.Name, "Page", "Startup", out startupPageValue)
                    && !string.IsNullOrWhiteSpace(startupPageValue);
                string startupPageFromParam = paramDefinesStartup ? startupPageValue.Trim() : null;

                string clientStartupCode = ResolveStartupCode(parameters, resolved.Name, "Client");
                foreach (ServerInfo server in topology.Servers)
                {
                    server.StartupCode = ResolveStartupCode(parameters, resolved.Name, server.Section);
                }

                IniEditor editor = new IniEditor(originalText);
                if (options.IsNetworked)
                {
                    ApplyNetworkedComputerSetupKeys(editor, resolved, topology, options.ComputerRole, clientStartupCode, paramDefinesStartup);
                }
                else
                {
                    ApplyComputerSetupKeys(editor, resolved, topology, clientStartupCode, paramDefinesStartup);
                }

                List<object> changes = editor.Changes.Cast<object>().ToList();
                List<object> servers = topology.Servers.Select(s => (object)s.ToDictionary(topology.Cluster)).ToList();

                if (dryRun)
                {
                    Dictionary<string, object> dryData = new Dictionary<string, object>
                    {
                        { "project_name", resolved.Name },
                        { "dry_run", true },
                        { "ini_path", iniPath },
                        { "cluster", topology.Cluster },
                        { "topology_mode", options.IsNetworked ? "networked" : "standalone" },
                        { "computer_role", options.ComputerRole },
                        { "clusters", topology.Clusters.Cast<object>().ToList() },
                        { "local_netaddr", topology.LocalNetAddr },
                        { "servers", servers },
                        { "startup_page_from_param", startupPageFromParam },
                        { "changes", changes },
                        { "change_count", changes.Count },
                        { "backups", new List<object>() }
                    };
                    return ToolResult.Success(dryData);
                }

                string operationId = null;
                List<string> backups = new List<string>();
                if (changes.Count > 0)
                {
                    operationId = Guid.NewGuid().ToString("N");
                    string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                    backups.Add(BackupIni(resolved.Name, iniPath, operationId, operationTimestamp));
                    byte[] updatedBytes = CitectIniCodec.EncodeIniBytes(editor.BuildText(), originalBytes);
                    IniStore().WriteAllBytesAtomic(iniPath, updatedBytes);
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", resolved.Name },
                    { "dry_run", false },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() },
                    { "ini_path", iniPath },
                    { "cluster", topology.Cluster },
                    { "topology_mode", options.IsNetworked ? "networked" : "standalone" },
                    { "computer_role", options.ComputerRole },
                    { "clusters", topology.Clusters.Cast<object>().ToList() },
                    { "local_netaddr", topology.LocalNetAddr },
                    { "servers", servers },
                    { "startup_page_from_param", startupPageFromParam },
                    { "changes", changes },
                    { "change_count", changes.Count }
                };
                return ToolResult.Success(data);
            }
            finally
            {
                if (writeLock != null)
                {
                    writeLock.Dispose();
                }
            }
        }

        private static string ResolveStartupCode(ParameterService parameters, string projectName, string section)
        {
            string value;
            if (parameters.TryResolveParameterValue(projectName, section, "StartupCode", out value) && value != null)
            {
                return value.Trim();
            }

            return string.Empty;
        }

        private static void ApplyComputerSetupKeys(
            IniEditor editor,
            ResolvedProject resolved,
            TopologySnapshot topology,
            string clientStartupCode,
            bool paramDefinesStartup)
        {
            string cluster = topology.Cluster;
            string projectDirectory = TrimTrailingSeparators(resolved.Directory);

            editor.Set("General", "MultiProcess", "1");
            editor.Set("LAN", "TCPIP", "0");
            editor.Set("Server", "AutoLoginMode", "1");

            editor.Set("CtEdit", "RUN", projectDirectory);
            editor.Set("CtEdit", "LASTDATABASE", resolved.Name);
            editor.Set("CtEdit", "LASTDATABASEPATH", projectDirectory);
            editor.Set("CtEdit", "LASTSETUPPATH", projectDirectory);

            editor.Set("Client", "ComputerRole", "0");
            editor.Set("Client", "FullLicense", "0");
            editor.Set("Client", "PartOfTrustedNetwork", "1");
            editor.Set("Client", "CPU", string.Empty);
            editor.Set("Client", "StartupCode", clientStartupCode);
            editor.Set("Client", "Events", string.Empty);
            editor.Set("Client", "Clusters", cluster);

            foreach (ServerInfo server in topology.Servers)
            {
                editor.Set(server.Section, "CPU", string.Empty);
                editor.Set(server.Section, "StartupCode", server.StartupCode ?? string.Empty);
                editor.Set(server.Section, "Events", string.Empty);
                editor.Set(server.Section, "Clusters", cluster);
            }

            if (paramDefinesStartup)
            {
                editor.Remove("Page", "Startup");
            }
        }

        /// <summary>
        /// Networked keys (Issue #80, extends ADR-0018): TCPIP on,
        /// MultiProcess on, AutoLoginMode only when this host runs
        /// servers, ComputerRole 0/1/2 by role, PartOfTrustedNetwork 1
        /// for server hosts and 0 for pure clients, Clusters comma-joined
        /// from the selected live clusters, and per-server sections only
        /// for the local-host matching rows (already filtered into
        /// <see cref="TopologySnapshot.Servers"/>).
        /// </summary>
        private static void ApplyNetworkedComputerSetupKeys(
            IniEditor editor,
            ResolvedProject resolved,
            TopologySnapshot topology,
            string computerRole,
            string clientStartupCode,
            bool paramDefinesStartup)
        {
            string projectDirectory = TrimTrailingSeparators(resolved.Directory);
            bool isServerAndClient = string.Equals(computerRole, "server_and_client", StringComparison.OrdinalIgnoreCase);
            string roleCode = isServerAndClient ? "0" : (string.Equals(computerRole, "control_client", StringComparison.OrdinalIgnoreCase) ? "1" : "2");
            string clustersJoined = string.Join(",", topology.Clusters.ToArray());

            editor.Set("General", "MultiProcess", "1");
            editor.Set("LAN", "TCPIP", "1");
            if (isServerAndClient)
            {
                editor.Set("Server", "AutoLoginMode", "1");
            }

            editor.Set("CtEdit", "RUN", projectDirectory);
            editor.Set("CtEdit", "LASTDATABASE", resolved.Name);
            editor.Set("CtEdit", "LASTDATABASEPATH", projectDirectory);
            editor.Set("CtEdit", "LASTSETUPPATH", projectDirectory);

            editor.Set("Client", "ComputerRole", roleCode);
            editor.Set("Client", "FullLicense", "0");
            editor.Set("Client", "PartOfTrustedNetwork", isServerAndClient ? "1" : "0");
            editor.Set("Client", "CPU", string.Empty);
            editor.Set("Client", "StartupCode", clientStartupCode);
            editor.Set("Client", "Events", string.Empty);
            editor.Set("Client", "Clusters", clustersJoined);

            foreach (ServerInfo server in topology.Servers)
            {
                editor.Set(server.Section, "CPU", string.Empty);
                editor.Set(server.Section, "StartupCode", server.StartupCode ?? string.Empty);
                editor.Set(server.Section, "Events", string.Empty);
                editor.Set(server.Section, "Clusters",
                    string.IsNullOrWhiteSpace(server.EffectiveCluster) ? topology.Cluster : server.EffectiveCluster);
            }

            if (paramDefinesStartup)
            {
                editor.Remove("Page", "Startup");
            }
        }

        // ------------------------------------------------------------------
        // Networked options (Issue #80; standalone defaults preserve the
        // exact ADR-0018 Spike A behavior)
        // ------------------------------------------------------------------

        private sealed class NetworkedOptions
        {
            public bool IsNetworked;
            public string ComputerRole;
            public string LocalComputer;
            public string LocalNetAddr;
            public List<string> RequestedClusters;
        }

        private static NetworkedOptions ParseNetworkedOptions(
            IReadOnlyDictionary<string, object> arguments, string projectName)
        {
            List<object> issues = new List<object>();

            string topologyModeRaw = TopologyToolArguments.OptionalString(arguments, "topology_mode");
            bool isNetworked = false;
            if (!string.IsNullOrWhiteSpace(topologyModeRaw))
            {
                if (string.Equals(topologyModeRaw, "standalone", StringComparison.OrdinalIgnoreCase))
                {
                    isNetworked = false;
                }
                else if (string.Equals(topologyModeRaw, "networked", StringComparison.OrdinalIgnoreCase))
                {
                    isNetworked = true;
                }
                else
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'topology_mode' must be \"standalone\" or \"networked\"; got '" + topologyModeRaw + "'.", "topology_mode"));
                }
            }

            string roleRaw = TopologyToolArguments.OptionalString(arguments, "computer_role");
            string computerRole = null;
            if (!string.IsNullOrWhiteSpace(roleRaw))
            {
                string lowered = roleRaw.Trim().ToLowerInvariant();
                if (lowered == "server_and_client" || lowered == "control_client" || lowered == "view_only")
                {
                    computerRole = lowered;
                }
                else
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'computer_role' must be \"server_and_client\", \"control_client\", or \"view_only\"; got '" + roleRaw + "'.", "computer_role"));
                }
            }

            string localComputer = TrimOrNull(TopologyToolArguments.OptionalString(arguments, "local_computer"));
            string localNetAddr = TrimOrNull(TopologyToolArguments.OptionalString(arguments, "local_netaddr"));

            List<string> requestedClusters = null;
            object rawClusters;
            if (arguments.TryGetValue("clusters", out rawClusters) && rawClusters != null)
            {
                IEnumerable enumerable = rawClusters as IEnumerable;
                if (enumerable == null || rawClusters is string)
                {
                    issues.Add(TopologyToolArguments.Issue("Argument 'clusters' must be an array of strings.", "clusters"));
                }
                else
                {
                    requestedClusters = new List<string>();
                    HashSet<string> seenClusters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    int itemCount = 0;
                    foreach (object item in enumerable)
                    {
                        itemCount++;
                        string text = item as string;
                        if (text == null || text.Trim().Length == 0)
                        {
                            issues.Add(TopologyToolArguments.Issue(
                                "Argument 'clusters[]' entries must be non-empty strings.", "clusters"));
                            continue;
                        }

                        string trimmed = text.Trim();
                        if (!seenClusters.Add(trimmed))
                        {
                            issues.Add(TopologyToolArguments.Issue(
                                "Argument 'clusters[]' contains duplicate Cluster name '" + trimmed + "'.", "clusters"));
                            continue;
                        }

                        requestedClusters.Add(trimmed);
                    }

                    if (itemCount == 0)
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Argument 'clusters' must not be empty when supplied.", "clusters"));
                    }
                }
            }

            bool bothLocal = localComputer != null && localNetAddr != null;
            if (bothLocal)
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Arguments 'local_computer' and 'local_netaddr' are mutually exclusive; supply at most one.", "local_netaddr"));
            }

            if (!isNetworked)
            {
                if (computerRole != null && computerRole != "server_and_client")
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'computer_role' \"" + computerRole + "\" is only valid with topology_mode \"networked\"; standalone Computer Setup is always server_and_client.", "computer_role"));
                }

                computerRole = "server_and_client";
            }
            else
            {
                if (computerRole == null && issues.Count == 0)
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'computer_role' is required when topology_mode is \"networked\".", "computer_role"));
                }
                else if (computerRole == null)
                {
                    // An invalid supplied role already recorded an issue;
                    // keep a placeholder so downstream checks stay safe.
                    computerRole = "server_and_client";
                }

                if (computerRole == "server_and_client")
                {
                    if (!bothLocal && localComputer == null && localNetAddr == null)
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Argument 'local_computer' or 'local_netaddr' is required when topology_mode is \"networked\" and computer_role is \"server_and_client\".", "local_computer"));
                    }
                }
                else
                {
                    if (localComputer != null || localNetAddr != null)
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Arguments 'local_computer'/'local_netaddr' must not be supplied for pure-client computer_role \"" + computerRole + "\"; a pure client runs no local servers.", "local_computer"));
                    }
                }
            }

            if (issues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "configure_computer_setup networked options failed validation; Citect.ini was not modified.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", issues }
                    }));
            }

            return new NetworkedOptions
            {
                IsNetworked = isNetworked,
                ComputerRole = computerRole,
                LocalComputer = localComputer,
                LocalNetAddr = localNetAddr,
                RequestedClusters = requestedClusters
            };
        }

        private static string TrimOrNull(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            return value.Trim();
        }

        private TopologySnapshot LoadAndValidateNetworkedTopology(ResolvedProject resolved, NetworkedOptions options)
        {
            List<object> issues = new List<object>();

            DomainTableDefinition clusterDefinition = DomainTableCatalog.Get(DomainTable.Cluster);
            List<string> liveClusters = new List<string>();
            HashSet<string> seenLiveClusters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DbfRecord record in LoadLiveRecords(resolved.Directory, clusterDefinition, issues))
            {
                string name = FieldString(record.Values, "NAME");
                if (name.Length > 0 && seenLiveClusters.Add(name))
                {
                    liveClusters.Add(name);
                }
            }

            if (liveClusters.Count == 0)
            {
                issues.Add(TopologyIssue(clusterDefinition, null, "NAME", null,
                    "Networked Computer Setup requires at least 1 live Cluster row in "
                    + clusterDefinition.CanonicalDbfFileName + "; found 0."));
            }

            List<string> selectedClusters = new List<string>();
            if (options.RequestedClusters != null)
            {
                foreach (string requested in options.RequestedClusters)
                {
                    string canonical = liveClusters.FirstOrDefault(
                        c => string.Equals(c, requested, StringComparison.OrdinalIgnoreCase));
                    if (canonical == null)
                    {
                        issues.Add(TopologyIssue(clusterDefinition, requested, "NAME", requested,
                            "Requested Cluster '" + requested + "' does not exist in live CLUSTER.DBF."));
                    }
                    else
                    {
                        selectedClusters.Add(canonical);
                    }
                }
            }
            else
            {
                selectedClusters.AddRange(liveClusters);
            }

            bool isServerAndClient = string.Equals(options.ComputerRole, "server_and_client", StringComparison.OrdinalIgnoreCase);
            string resolvedLocalNetAddr = null;
            if (isServerAndClient)
            {
                if (options.LocalComputer != null)
                {
                    DomainTableDefinition computerDefinition = DomainTableCatalog.Get(DomainTable.Computer);
                    string dnsName = null;
                    bool found = false;
                    foreach (DbfRecord record in LoadLiveRecords(resolved.Directory, computerDefinition, issues))
                    {
                        if (string.Equals(FieldString(record.Values, "NAME"), options.LocalComputer, StringComparison.OrdinalIgnoreCase))
                        {
                            found = true;
                            dnsName = FieldString(record.Values, "DNSNAME");
                            break;
                        }
                    }

                    if (!found)
                    {
                        issues.Add(TopologyIssue(computerDefinition, options.LocalComputer, "NAME", options.LocalComputer,
                            "local_computer '" + options.LocalComputer + "' does not exist in live COMPUTER.DBF."));
                    }
                    else if (string.IsNullOrWhiteSpace(dnsName))
                    {
                        issues.Add(TopologyIssue(computerDefinition, options.LocalComputer, "DNSNAME", dnsName,
                            "local_computer '" + options.LocalComputer + "' has an empty DNSNAME in live COMPUTER.DBF; Networked Computer Setup requires a non-empty local host address."));
                    }
                    else
                    {
                        resolvedLocalNetAddr = dnsName.Trim();
                    }
                }
                else
                {
                    resolvedLocalNetAddr = options.LocalNetAddr != null ? options.LocalNetAddr.Trim() : null;
                }
            }

            List<ServerInfo> servers = new List<ServerInfo>();
            if (isServerAndClient)
            {
                RoleSpec[] roleSpecs =
                {
                    new RoleSpec(DomainTable.AlarmServer, "alarm_server", "Alarm"),
                    new RoleSpec(DomainTable.Scanner, "io_server", "IOServer"),
                    new RoleSpec(DomainTable.TrendServer, "trend_server", "Trend"),
                    new RoleSpec(DomainTable.ReportServer, "report_server", "Report")
                };

                foreach (RoleSpec spec in roleSpecs)
                {
                    DomainTableDefinition definition = DomainTableCatalog.Get(spec.Table);
                    foreach (DbfRecord record in LoadLiveRecords(resolved.Directory, definition, issues))
                    {
                        string name = FieldString(record.Values, "NAME");
                        if (name.Length == 0)
                        {
                            continue;
                        }

                        string clusterRef = FieldString(record.Values, "CLUSTER");
                        string netaddr = FieldString(record.Values, "NETADDR");
                        string effectiveCluster;
                        if (clusterRef.Length > 0)
                        {
                            effectiveCluster = clusterRef;
                        }
                        else if (liveClusters.Count == 1)
                        {
                            effectiveCluster = liveClusters[0];
                        }
                        else if (selectedClusters.Count > 0)
                        {
                            effectiveCluster = selectedClusters[0];
                        }
                        else
                        {
                            effectiveCluster = string.Empty;
                        }

                        bool clusterSelected = clusterRef.Length == 0
                            || selectedClusters.Any(c => string.Equals(c, clusterRef, StringComparison.OrdinalIgnoreCase));
                        bool localMatch = resolvedLocalNetAddr != null
                            && string.Equals(netaddr.Trim(), resolvedLocalNetAddr, StringComparison.OrdinalIgnoreCase);
                        if (!clusterSelected || !localMatch)
                        {
                            continue;
                        }

                        servers.Add(new ServerInfo
                        {
                            Role = spec.Role,
                            IniPrefix = spec.IniPrefix,
                            Name = name,
                            Mode = FieldString(record.Values, "MODE"),
                            ClusterRef = clusterRef,
                            EffectiveCluster = effectiveCluster,
                            NetAddr = netaddr,
                            Section = spec.IniPrefix + "." + effectiveCluster + "." + name,
                            StartupCode = string.Empty
                        });
                    }
                }

                if (servers.Count == 0 && resolvedLocalNetAddr != null && selectedClusters.Count > 0)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "field", "local_netaddr" },
                        {
                            "message", "No live server rows match local host address '" + resolvedLocalNetAddr
                                + "' in the selected Cluster(s); Networked Computer Setup with computer_role \"server_and_client\" requires at least one."
                        }
                    });
                }
            }

            if (issues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Networked Computer Setup topology validation failed; Citect.ini was not modified.",
                    new Dictionary<string, object>
                    {
                        { "project_name", resolved.Name },
                        { "issues", issues }
                    });
            }

            return new TopologySnapshot
            {
                Cluster = selectedClusters.Count > 0 ? selectedClusters[0] : null,
                Clusters = selectedClusters,
                LocalNetAddr = resolvedLocalNetAddr,
                Servers = servers
            };
        }

        // ------------------------------------------------------------------
        // Guards (system -> studio -> runtime -> per-Project write lock)
        // ------------------------------------------------------------------

        private ProjectWriteLock AcquireGuardsOrNull(string projectName, bool takeLock)
        {
            if (SystemProjectClassifier.IsSystemProject(projectName))
            {
                throw new ToolException(
                    ToolErrorCode.SystemProjectReadonly,
                    "Project '" + projectName + "' is a System Project and is read-only.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "system_project" }
                    });
            }

            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "configure_computer_setup requires a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectStudioRunning())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; Computer Setup writes are blocked (Studio Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "studio_running" }
                    });
            }

            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; Computer Setup writes are blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" }
                    });
            }

            if (!takeLock)
            {
                return null;
            }

            ProjectLockOwnerInfo owner;
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), projectName, out owner);
            if (writeLock == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Project '" + projectName + "' is already being written by another CitechMcp process (write lock held).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "project_write_lock_held" },
                        { "lock_file", owner != null ? owner.LockFilePath : null },
                        { "owner_pid", owner != null && owner.OwnerPid.HasValue ? (object)owner.OwnerPid.Value : null },
                        { "owner_timestamp", owner != null ? owner.OwnerTimestamp : null },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "The per-Project write lock is held by another process; retry after it completes.", "project_name"))
                        }
                    });
            }

            return writeLock;
        }

        private string ResolveLocksDirectory()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.LocksDirectoryOverride))
            {
                return _context.LocksDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "locks");
        }

        private string ResolveBackupsRoot()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.BackupsDirectoryOverride))
            {
                return _context.BackupsDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "backups");
        }

        private static void ValidateSingleSegmentProjectName(string projectName)
        {
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'project_name' must be a single Project name without path separators.", "project_name"))
                        }
                    }));
            }
        }

        // ------------------------------------------------------------------
        // Project resolution (MASTER.DBF registration + directory)
        // ------------------------------------------------------------------

        private sealed class ResolvedProject
        {
            public string Name;
            public string Directory;
        }

        private sealed class MasterRow
        {
            public string Name;
            public string Path;
        }

        private sealed class MasterRegistry
        {
            public bool FilePresent;
            public readonly Dictionary<string, MasterRow> Rows =
                new Dictionary<string, MasterRow>(StringComparer.OrdinalIgnoreCase);
        }

        private ResolvedProject ResolveProject(string projectName)
        {
            string userRoot = ResolveUserRootOrNull();
            MasterRegistry registry = LoadMasterRegistry(userRoot);

            MasterRow row = null;
            bool hasRow = registry.Rows.TryGetValue(projectName, out row);
            if (registry.FilePresent && !hasRow)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectName + "' is not registered in MASTER.DBF.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "not_registered" },
                        { "master_dbf", MasterDbfFileName }
                    });
            }

            string displayName = hasRow && !string.IsNullOrWhiteSpace(row.Name) ? row.Name : projectName;

            string directory = ResolveExistingDirectory(displayName, projectName, row, userRoot);
            if (directory == null)
            {
                string reason = hasRow
                    ? (string.IsNullOrWhiteSpace(row.Path) ? "path_blank_or_unresolvable" : "directory_missing")
                    : "not_registered";
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectName + "' was not found.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", reason }
                    });
            }

            return new ResolvedProject
            {
                Name = displayName,
                Directory = TrimTrailingSeparators(directory)
            };
        }

        private string ResolveExistingDirectory(
            string displayName, string projectName, MasterRow row, string userRoot)
        {
            // Host first (production: the resolved user root, --user-root
            // override included), then the isolated user root itself, then
            // the MASTER.DBF PATH — the same precedence the Parameter
            // service's Include-chain resolution uses, so an isolated run
            // can never escape onto a copied registry's real-install PATH
            // while its own Project directory exists locally.
            string fromHost = null;
            try
            {
                fromHost = _context.HostEnvironment.ResolveProjectDirectory(displayName);
                if (string.IsNullOrWhiteSpace(fromHost))
                {
                    fromHost = _context.HostEnvironment.ResolveProjectDirectory(projectName);
                }
            }
            catch (Exception)
            {
                fromHost = null;
            }

            if (!string.IsNullOrWhiteSpace(fromHost) && Directory.Exists(fromHost))
            {
                return fromHost;
            }

            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, displayName);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                string enumerated = FindDirectoryCaseInsensitive(userRoot, displayName);
                if (enumerated != null)
                {
                    return enumerated;
                }
            }

            if (row != null && !string.IsNullOrWhiteSpace(row.Path))
            {
                string fromRegistry = TrimTrailingSeparators(row.Path.Trim());
                if (Directory.Exists(fromRegistry))
                {
                    return fromRegistry;
                }
            }

            return null;
        }

        private static MasterRegistry LoadMasterRegistry(string userRoot)
        {
            MasterRegistry registry = new MasterRegistry();
            if (string.IsNullOrWhiteSpace(userRoot))
            {
                return registry;
            }

            string masterPath = FindFileCaseInsensitive(userRoot, MasterDbfFileName);
            if (masterPath == null)
            {
                return registry;
            }

            try
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(masterPath);
                if (table.FindField("NAME") == null || table.FindField("PATH") == null)
                {
                    // An unreadable registry shape registers nothing; the
                    // caller falls back to host/user-root resolution.
                    return registry;
                }

                registry.FilePresent = true;
                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string name = FieldString(record.Values, "NAME");
                    if (name.Length == 0 || registry.Rows.ContainsKey(name))
                    {
                        continue;
                    }

                    registry.Rows[name] = new MasterRow
                    {
                        Name = name,
                        Path = FieldString(record.Values, "PATH")
                    };
                }
            }
            catch (DbfFormatException)
            {
                return new MasterRegistry();
            }

            return registry;
        }

        private string ResolveUserRootOrNull()
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                return null;
            }

            try
            {
                ResolvedPath resolved = _context.HostEnvironment.ResolveUserRootPath();
                if (resolved != null && !string.IsNullOrWhiteSpace(resolved.Path))
                {
                    return resolved.Path;
                }
            }
            catch (Exception)
            {
                // Fall through to the plain resolver.
            }

            try
            {
                return _context.HostEnvironment.ResolveUserRoot();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string FindDirectoryCaseInsensitive(string parentDirectory, string name)
        {
            if (string.IsNullOrWhiteSpace(parentDirectory) || !Directory.Exists(parentDirectory))
            {
                return null;
            }

            foreach (string directory in Directory.GetDirectories(parentDirectory))
            {
                if (string.Equals(
                    Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    name, StringComparison.OrdinalIgnoreCase))
                {
                    return directory;
                }
            }

            return null;
        }

        private static string FindFileCaseInsensitive(string directory, string fileName)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return null;
            }

            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        // ------------------------------------------------------------------
        // Standalone topology validation (Spike A lock 1)
        // ------------------------------------------------------------------

        private sealed class ServerInfo
        {
            public string Role;
            public string IniPrefix;
            public string Name;
            public string Mode;
            public string ClusterRef;
            public string EffectiveCluster;
            public string NetAddr;
            public string Section;
            public string StartupCode;

            public Dictionary<string, object> ToDictionary(string cluster)
            {
                return new Dictionary<string, object>
                {
                    { "role", Role },
                    { "name", Name },
                    { "cluster", string.IsNullOrWhiteSpace(EffectiveCluster) ? cluster : EffectiveCluster },
                    { "mode", Mode ?? string.Empty },
                    { "netaddr", NetAddr ?? string.Empty },
                    { "section", Section }
                };
            }
        }

        private sealed class RoleSpec
        {
            public DomainTable Table;
            public string Role;
            public string IniPrefix;

            public RoleSpec(DomainTable table, string role, string iniPrefix)
            {
                Table = table;
                Role = role;
                IniPrefix = iniPrefix;
            }
        }

        private sealed class TopologySnapshot
        {
            public string Cluster;
            public List<string> Clusters;
            public string LocalNetAddr;
            public List<ServerInfo> Servers;
        }

        private TopologySnapshot LoadAndValidateTopology(ResolvedProject resolved)
        {
            List<object> issues = new List<object>();
            HashSet<string> localAddresses = BuildLocalAddressSet();

            DomainTableDefinition clusterDefinition = DomainTableCatalog.Get(DomainTable.Cluster);
            List<DbfRecord> clusterRows = LoadLiveRecords(resolved.Directory, clusterDefinition, issues)
                .Where(r => FieldString(r.Values, "NAME").Length > 0)
                .ToList();

            string clusterName = null;
            if (clusterRows.Count != 1)
            {
                issues.Add(TopologyIssue(clusterDefinition, null, "NAME", null,
                    "Standalone Computer Setup requires exactly 1 live Cluster row in "
                    + clusterDefinition.CanonicalDbfFileName + "; found " + clusterRows.Count + "."));
            }

            if (clusterRows.Count > 0)
            {
                clusterName = FieldString(clusterRows[0].Values, "NAME");
            }

            // Servers in Wizard section order (Alarm, IOServer(s), Trend,
            // Report); stored order within each table.
            RoleSpec[] roleSpecs =
            {
                new RoleSpec(DomainTable.AlarmServer, "alarm_server", "Alarm"),
                new RoleSpec(DomainTable.Scanner, "io_server", "IOServer"),
                new RoleSpec(DomainTable.TrendServer, "trend_server", "Trend"),
                new RoleSpec(DomainTable.ReportServer, "report_server", "Report")
            };

            List<ServerInfo> servers = new List<ServerInfo>();
            foreach (RoleSpec spec in roleSpecs)
            {
                DomainTableDefinition definition = DomainTableCatalog.Get(spec.Table);
                foreach (DbfRecord record in LoadLiveRecords(resolved.Directory, definition, issues))
                {
                    string name = FieldString(record.Values, "NAME");
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    string mode = FieldString(record.Values, "MODE");
                    string clusterRef = FieldString(record.Values, "CLUSTER");
                    string netaddr = FieldString(record.Values, "NETADDR");

                    string modeUpper = (mode ?? string.Empty).ToUpperInvariant();
                    if (modeUpper.Contains("STANDBY") || modeUpper.Contains("SECONDARY"))
                    {
                        issues.Add(TopologyIssue(definition, name, "MODE", mode,
                            "Server '" + name + "' in table '" + definition.WireName + "' is a standby/secondary server (MODE='"
                            + mode + "'); standalone Computer Setup requires Primary/blank server modes only."));
                    }

                    if (clusterName != null && clusterRef.Length > 0
                        && !string.Equals(clusterRef, clusterName, StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(TopologyIssue(definition, name, "CLUSTER", clusterRef,
                            "Server '" + name + "' in table '" + definition.WireName + "' references Cluster '"
                            + clusterRef + "' instead of the single Project Cluster '" + clusterName + "'."));
                    }

                    if (!IsLocalAddress(netaddr, localAddresses))
                    {
                        issues.Add(TopologyIssue(definition, name, "NETADDR", netaddr,
                            "Server '" + name + "' in table '" + definition.WireName + "' has a non-local NETADDR '"
                            + netaddr + "'; standalone Computer Setup requires a local address (blank, localhost, this machine, or loopback)."));
                    }

                    servers.Add(new ServerInfo
                    {
                        Role = spec.Role,
                        IniPrefix = spec.IniPrefix,
                        Name = name,
                        Mode = mode,
                        ClusterRef = clusterRef,
                        NetAddr = netaddr,
                        StartupCode = string.Empty
                    });
                }
            }

            DomainTableDefinition computerDefinition = DomainTableCatalog.Get(DomainTable.Computer);
            foreach (DbfRecord record in LoadLiveRecords(resolved.Directory, computerDefinition, issues))
            {
                string dnsName = FieldString(record.Values, "DNSNAME");
                if (!IsLocalAddress(dnsName, localAddresses))
                {
                    issues.Add(TopologyIssue(
                        computerDefinition,
                        FieldString(record.Values, "NAME"),
                        "DNSNAME",
                        dnsName,
                        "Computer '" + FieldString(record.Values, "NAME") + "' has a non-local DNSNAME '"
                        + dnsName + "'; standalone Computer Setup requires local Computer addresses only."));
                }
            }

            if (issues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Standalone Computer Setup topology validation failed; Citect.ini was not modified.",
                    new Dictionary<string, object>
                    {
                        { "project_name", resolved.Name },
                        { "issues", issues }
                    });
            }

            foreach (ServerInfo server in servers)
            {
                server.Section = server.IniPrefix + "." + clusterName + "." + server.Name;
                server.EffectiveCluster = clusterName;
            }

            return new TopologySnapshot
            {
                Cluster = clusterName,
                Clusters = new List<string> { clusterName },
                LocalNetAddr = null,
                Servers = servers
            };
        }

        private static Dictionary<string, object> TopologyIssue(
            DomainTableDefinition definition, string name, string field, string value, string message)
        {
            Dictionary<string, object> issue = new Dictionary<string, object>
            {
                { "table", definition.WireName },
                { "dbf_file", definition.CanonicalDbfFileName },
                { "field", field },
                { "message", message }
            };
            if (name != null)
            {
                issue["name"] = name;
            }

            if (value != null)
            {
                issue["value"] = value;
            }

            return issue;
        }

        private static List<DbfRecord> LoadLiveRecords(
            string projectDirectory, DomainTableDefinition definition, List<object> issues)
        {
            List<DbfRecord> live = new List<DbfRecord>();
            string filePath = FindFileCaseInsensitive(projectDirectory, definition.CanonicalDbfFileName);
            if (filePath == null)
            {
                // A missing server/computer table contributes zero rows; a
                // missing cluster table surfaces as the exactly-1-cluster
                // validation issue in the caller.
                return live;
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                issues.Add(TopologyIssue(definition, null, null, null,
                    "Table '" + definition.WireName + "' (" + definition.CanonicalDbfFileName
                    + ") is not a readable dBASE III file: " + ex.Message));
                return live;
            }

            if (table.FindField("NAME") == null)
            {
                issues.Add(TopologyIssue(definition, null, "NAME", null,
                    "Table '" + definition.WireName + "' (" + definition.CanonicalDbfFileName + ") has no NAME field."));
                return live;
            }

            foreach (DbfRecord record in table.Records)
            {
                if (!record.IsDeleted)
                {
                    live.Add(record);
                }
            }

            return live;
        }

        private static HashSet<string> BuildLocalAddressSet()
        {
            HashSet<string> local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            local.Add("localhost");
            string machineName = global::System.Environment.MachineName;
            if (!string.IsNullOrWhiteSpace(machineName))
            {
                local.Add(machineName.Trim());
            }

            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    IPInterfaceProperties properties = nic.GetIPProperties();
                    if (properties == null)
                    {
                        continue;
                    }

                    foreach (UnicastIPAddressInformation address in properties.UnicastAddresses)
                    {
                        if (address != null && address.Address != null)
                        {
                            local.Add(address.Address.ToString());
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Local-NIC discovery is best-effort; localhost, the machine
                // name, and loopback checks above still apply.
            }

            return local;
        }

        private static bool IsLocalAddress(string value, HashSet<string> localAddresses)
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return true;
            }

            if (localAddresses.Contains(trimmed))
            {
                return true;
            }

            IPAddress parsed;
            if (IPAddress.TryParse(trimmed, out parsed))
            {
                return IPAddress.IsLoopback(parsed) || localAddresses.Contains(parsed.ToString());
            }

            return false;
        }

        // ------------------------------------------------------------------
        // INI resolution, read, Snapshot Backup
        // ------------------------------------------------------------------

        private ICitectIniStore IniStore()
        {
            return _context != null ? _context.CitectIniStore : null;
        }

        private string ResolveIniPathOrThrow(ResolvedProject resolved)
        {
            ICitectIniStore store = IniStore();
            if (store == null)
            {
                throw IniNotFound(resolved, null, "ini_store_missing",
                    "No Citect.ini store is configured for configure_computer_setup.");
            }

            string iniPath = null;
            try
            {
                iniPath = store.ResolveIniPath();
            }
            catch (Exception)
            {
                iniPath = null;
            }

            bool exists = false;
            if (!string.IsNullOrWhiteSpace(iniPath))
            {
                try
                {
                    exists = store.Exists(iniPath);
                }
                catch (Exception)
                {
                    exists = false;
                }
            }

            if (string.IsNullOrWhiteSpace(iniPath) || !exists)
            {
                throw IniNotFound(resolved, iniPath, "ini_not_found",
                    "Citect.ini could not be resolved (honoring --user-root / CITECHMCP_USER_ROOT isolation, "
                    + "with no fallback to the workstation production INI); create the sibling Config\\citect.ini "
                    + "for the isolated user root or run without an override.");
            }

            return iniPath;
        }

        private static ToolException IniNotFound(
            ResolvedProject resolved, string iniPath, string reason, string message)
        {
            return new ToolException(
                ToolErrorCode.NotFound,
                message,
                new Dictionary<string, object>
                {
                    { "project_name", resolved.Name },
                    { "ini_path", iniPath },
                    { "reason", reason }
                });
        }

        private byte[] ReadIniOrThrow(ResolvedProject resolved, string iniPath)
        {
            try
            {
                return IniStore().ReadAllBytes(iniPath);
            }
            catch (Exception ex)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Citect.ini could not be read: " + ex.Message,
                    new Dictionary<string, object>
                    {
                        { "project_name", resolved.Name },
                        { "ini_path", iniPath },
                        { "reason", "ini_read_failed" }
                    });
            }
        }

        private string BackupIni(string projectName, string iniPath, string operationId, string operationTimestamp)
        {
            string backupDirectory = Path.Combine(ResolveBackupsRoot(), projectName.Trim());
            string actualFileName = Path.GetFileName(iniPath);
            string candidate = SnapshotBackupStore.CopySnapshot(
                iniPath, backupDirectory, actualFileName, operationId, operationTimestamp);
            SnapshotBackupStore.PruneSource(backupDirectory, actualFileName);
            return candidate;
        }

        // ------------------------------------------------------------------
        // Surgical INI editor (line-oriented; preserves every untouched
        // byte: unrelated sections/keys, comments, blank lines, per-line
        // endings, and existing key casing)
        // ------------------------------------------------------------------

        private sealed class IniLine
        {
            public string Content;
            public string Ending;
        }

        private sealed class IniEditor
        {
            private readonly List<IniLine> _lines;
            private readonly string _lineEnding;

            public IniEditor(string text)
            {
                _lines = SplitIniLines(text ?? string.Empty);
                _lineEnding = DetectLineEnding(_lines);
                Changes = new List<Dictionary<string, object>>();
            }

            public List<Dictionary<string, object>> Changes { get; }

            public void Set(string section, string key, string value)
            {
                string newValue = value ?? string.Empty;
                int headerIndex;
                int endIndex;
                if (!FindSection(section, out headerIndex, out endIndex))
                {
                    AppendSection(section, key, newValue);
                    AddChange(section, key, null, newValue);
                    return;
                }

                int keyIndex;
                string before;
                if (FindKey(headerIndex, endIndex, key, out keyIndex, out before))
                {
                    if (!string.Equals(before, newValue, StringComparison.Ordinal))
                    {
                        IniLine line = _lines[keyIndex];
                        int equals = line.Content.IndexOf('=');
                        line.Content = line.Content.Substring(0, equals + 1) + newValue;
                        AddChange(section, key, before, newValue);
                    }

                    return;
                }

                if (endIndex >= _lines.Count && _lines.Count > 0
                    && string.IsNullOrEmpty(_lines[_lines.Count - 1].Ending))
                {
                    _lines[_lines.Count - 1].Ending = _lineEnding;
                }

                _lines.Insert(endIndex, new IniLine { Content = key + "=" + newValue, Ending = _lineEnding });
                AddChange(section, key, null, newValue);
            }

            public void Remove(string section, string key)
            {
                // Remove EVERY matching key across ALL matching sections
                // (duplicate keys in one section and duplicate sections
                // alike), recording each removal in document order.
                var removals = new List<KeyValuePair<int, string>>();
                string currentSection = null;
                for (int i = 0; i < _lines.Count; i++)
                {
                    string parsedSection;
                    if (TryParseHeader(_lines[i], out parsedSection))
                    {
                        currentSection = parsedSection;
                        continue;
                    }

                    if (currentSection == null
                        || !string.Equals(currentSection, section, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string trimmed = _lines[i].Content.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith(";") || trimmed.StartsWith("#"))
                    {
                        continue;
                    }

                    int equals = _lines[i].Content.IndexOf('=');
                    if (equals <= 0)
                    {
                        continue;
                    }

                    string foundKey = _lines[i].Content.Substring(0, equals).Trim();
                    if (string.Equals(foundKey, key, StringComparison.OrdinalIgnoreCase))
                    {
                        string before = _lines[i].Content.Substring(equals + 1).Trim();
                        removals.Add(new KeyValuePair<int, string>(i, before));
                    }
                }

                for (int r = removals.Count - 1; r >= 0; r--)
                {
                    _lines.RemoveAt(removals[r].Key);
                }

                foreach (KeyValuePair<int, string> removal in removals)
                {
                    AddChange(section, key, removal.Value, null);
                }
            }

            public string BuildText()
            {
                StringBuilder builder = new StringBuilder();
                foreach (IniLine line in _lines)
                {
                    builder.Append(line.Content);
                    builder.Append(line.Ending);
                }

                return builder.ToString();
            }

            private void AppendSection(string section, string key, string value)
            {
                if (_lines.Count > 0 && string.IsNullOrEmpty(_lines[_lines.Count - 1].Ending))
                {
                    _lines[_lines.Count - 1].Ending = _lineEnding;
                }

                _lines.Add(new IniLine { Content = "[" + section + "]", Ending = _lineEnding });
                _lines.Add(new IniLine { Content = key + "=" + value, Ending = _lineEnding });
            }

            private void AddChange(string section, string key, string before, string after)
            {
                Changes.Add(new Dictionary<string, object>
                {
                    { "section", section },
                    { "key", key },
                    { "before", before },
                    { "after", after }
                });
            }

            private bool FindSection(string section, out int headerIndex, out int endIndex)
            {
                headerIndex = -1;
                endIndex = _lines.Count;
                for (int i = 0; i < _lines.Count; i++)
                {
                    string name;
                    if (!TryParseHeader(_lines[i], out name))
                    {
                        continue;
                    }

                    if (headerIndex >= 0)
                    {
                        endIndex = i;
                        break;
                    }

                    if (string.Equals(name, section, StringComparison.OrdinalIgnoreCase))
                    {
                        headerIndex = i;
                    }
                }

                if (headerIndex < 0)
                {
                    endIndex = _lines.Count;
                    return false;
                }

                return true;
            }

            private bool FindKey(int headerIndex, int endIndex, string key, out int keyIndex, out string value)
            {
                keyIndex = -1;
                value = null;
                for (int i = headerIndex + 1; i < endIndex; i++)
                {
                    string trimmed = _lines[i].Content.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith(";") || trimmed.StartsWith("#"))
                    {
                        continue;
                    }

                    int equals = _lines[i].Content.IndexOf('=');
                    if (equals <= 0)
                    {
                        continue;
                    }

                    string foundKey = _lines[i].Content.Substring(0, equals).Trim();
                    if (string.Equals(foundKey, key, StringComparison.OrdinalIgnoreCase))
                    {
                        keyIndex = i;
                        value = _lines[i].Content.Substring(equals + 1).Trim();
                        return true;
                    }
                }

                return false;
            }

            private static bool TryParseHeader(IniLine line, out string sectionName)
            {
                sectionName = null;
                string trimmed = line.Content.Trim();
                if (trimmed.Length >= 2 && trimmed.StartsWith("[", StringComparison.Ordinal)
                    && trimmed.EndsWith("]", StringComparison.Ordinal))
                {
                    sectionName = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    return true;
                }

                return false;
            }

            private static string DetectLineEnding(List<IniLine> lines)
            {
                foreach (IniLine line in lines)
                {
                    if (!string.IsNullOrEmpty(line.Ending))
                    {
                        return line.Ending;
                    }
                }

                return "\r\n";
            }

            private static List<IniLine> SplitIniLines(string text)
            {
                List<IniLine> lines = new List<IniLine>();
                int start = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\r' || text[i] == '\n')
                    {
                        int endingStart = i;
                        if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        {
                            i++;
                        }

                        lines.Add(new IniLine
                        {
                            Content = text.Substring(start, endingStart - start),
                            Ending = text.Substring(endingStart, i - endingStart + 1)
                        });
                        start = i + 1;
                    }
                }

                if (start < text.Length)
                {
                    lines.Add(new IniLine { Content = text.Substring(start), Ending = string.Empty });
                }

                return lines;
            }
        }

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------

        private static string FieldString(IReadOnlyDictionary<string, object> values, string fieldName)
        {
            object value = null;
            if (values == null || !values.TryGetValue(fieldName, out value))
            {
                if (values != null)
                {
                    foreach (KeyValuePair<string, object> pair in values)
                    {
                        if (string.Equals(pair.Key, fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            value = pair.Value;
                            break;
                        }
                    }
                }
            }

            return TopologyToolArguments.Stringify(value).Trim();
        }

        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            string trimmed = path.Trim();
            while (trimmed.Length > 3
                && (trimmed.EndsWith("\\", StringComparison.Ordinal) || trimmed.EndsWith("/", StringComparison.Ordinal)))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }

            return trimmed;
        }
    }
}
