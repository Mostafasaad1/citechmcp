using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Build
{
    /// <summary>
    /// Shared mapping of Citect DBF file stems to vendor <c>ReIndex.exe</c>
    /// key columns (ADR 0011) plus the write-through helper that rebuilds a
    /// table's <c>.ndx</c> immediately after an atomic DBF write while
    /// Studio is guaranteed closed (Studio Lockout). Keeping indexes fresh
    /// on write eliminates <c>F4019</c> compile failures and avoids the
    /// post-graphics <c>pack_project</c> Studio Lockout deadlock.
    /// </summary>
    internal static class ProjectIndexHelper
    {
        private static readonly Dictionary<string, string> IndexKeyColumns = BuildIndexKeyColumns();

        private static Dictionary<string, string> BuildIndexKeyColumns()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DomainTableDefinition definition in DomainTableCatalog.All)
            {
                string column = definition.IdentityKeyFields.Contains("NAME")
                    ? "NAME"
                    : definition.IdentityKeyFields[0];
                map[definition.DbfFileStem] = column;
            }

            map["pages"] = "NAME";
            // Ticket #26 pgdynobj probe (temp copy of the captured
            // Include pgdynobj.DBF, vendor ReIndex.exe): PAGE exits 0
            // and recreates a byte-identical pgdynobj.NDX, NAME exits 5
            // (no such column; the header's first field is PAGE), and
            // TYPE/AN exit 0 but produce different wrong-sized indexes
            // (ReIndex accepts any existing column), so PAGE is the
            // proven vendor key.
            map["pgdynobj"] = "PAGE";
            // MixerTankLive live evidence (2026-12-12): pack rewrites
            // PGBUTTON.DBF when button rows are removed, deletes its
            // stale .NDX, and (without this mapping) never rebuilds it,
            // leaving compile with F4019 "File not indexed" and the
            // Builder stuck on "Get Fields Info / Buttons / Cannot open
            // file" modals. Vendor probe on a temp copy of the captured
            // MixerTankLive pgbutton.DBF: ReIndex.exe with PAGE exits 0
            // and recreates a 73216-byte pgbutton.NDX (same PAGE-first
            // convention as pgdynobj).
            map["pgbutton"] = "PAGE";
            // ReactorAnimV31 live evidence (2026-12-13): native pack
            // rewrites PGTOUCH.DBF when page recreation leaves deleted
            // touch rows, deletes its stale .NDX, and (without this
            // mapping) never rebuilds it, leaving compile with F4019
            // "File not indexed" on PGTOUCH.DBF. Vendor probe on a temp
            // copy of the captured ReactorAnimV31 pgtouch.DBF (header
            // first field PAGE): ReIndex.exe with PAGE exits 0
            // ("result: 0") and recreates a 43520-byte pgtouch.NDX —
            // byte-size identical to the known-good CoolingLoopV3
            // starter-shipped index.
            map["pgtouch"] = "PAGE";
            // WaterPlantV32 live evidence (2026-12-13): native pack
            // rewrites PGTREND.DBF when a page holding a Trend Object
            // is recreated (deleted trend rows removed), deletes its
            // stale .NDX, and (without this mapping) never rebuilds
            // it, leaving compile with F4019 "File not indexed" on
            // PGTREND.DBF. Vendor probe on a temp copy of the captured
            // WaterPlantV32 pgtrend.DBF (header first field PAGE, then
            // AN/TRENDNO/PEN1..): ReIndex.exe with PAGE exits 0
            // ("result: 0") and recreates pgtrend.NDX.
            map["pgtrend"] = "PAGE";
            // Ticket #60 / ADR-0022 Probe 2 (2026-12-13): exhaustive
            // vendor audit of all 19 pg*.dbf stems (21 projects each,
            // ReIndex.exe on temp copies): key = first header field,
            // proven by a byte-size-identical recreated .NDX (exit 0
            // alone never proves a key — ReIndex accepts any existing
            // column). 18 stems key on PAGE; pglang's only field is
            // NATIVE (PAGE exits 5). Adds the 15 stems missing from
            // the reactive pgdynobj/pgbutton/pgtouch/pgtrend patches.
            map["pgadv"] = "PAGE";
            map["pgalmind"] = "PAGE";
            map["pgansym"] = "PAGE";
            map["pgbar"] = "PAGE";
            map["pgcol"] = "PAGE";
            map["pgkey"] = "PAGE";
            map["pglibobj"] = "PAGE";
            map["pgnum"] = "PAGE";
            map["pgsizmve"] = "PAGE";
            map["pgslider"] = "PAGE";
            map["pgstr"] = "PAGE";
            map["pgsym"] = "PAGE";
            map["pgtext"] = "PAGE";
            map["pgvertex"] = "PAGE";
            map["pglang"] = "NATIVE";
            // Phase N live probe: vendor ReIndex rejects EQUIP on its
            // logical identity NAME (exit 9) and accepts CLUSTER
            // (exit 0, index created) — the vendor DbaIndexManager key
            // for EQUIP is CLUSTER, not our NAME identity contract.
            map["equip"] = "CLUSTER";
            // Ticket #36 evidence (2026-12-12): no installed project
            // (17 User projects scanned, compiled projects included)
            // ships a param.NDX companion: param.dbf is not
            // vendor-indexed (it is read sequentially as project
            // parameters), so no rebuild is ever requested for it. The
            // catalog loop above would otherwise map param -> NAME
            // (identity contains NAME); remove it so post-write stale
            // .ndx cleanup stays a plain deletion with no spurious
            // ReIndex.exe invocation.
            map.Remove("param");
            return map;
        }

        public static bool TryGetKeyColumn(string stem, out string keyColumn)
        {
            keyColumn = null;
            if (string.IsNullOrWhiteSpace(stem))
            {
                return false;
            }

            return IndexKeyColumns.TryGetValue(stem, out keyColumn);
        }

        /// <summary>
        /// Immediately rebuilds the sibling <c>.ndx</c> for a just-written
        /// known-key DBF table when <see cref="ToolContext.IndexRebuilder"/>
        /// is wired (production composition). When no rebuilder is wired
        /// (offline unit tests) or the table stem is not a known project
        /// table (e.g. <c>MASTER.DBF</c>), this is a no-op. Failures are
        /// logged as warnings and never roll back the committed DBF write.
        /// </summary>
        public static void TryRebuildAfterWrite(ToolContext context, string directory, string actualFileName)
        {
            if (context == null || context.IndexRebuilder == null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(actualFileName))
            {
                return;
            }

            string stem = Path.GetFileNameWithoutExtension(actualFileName);
            string keyColumn;
            if (!TryGetKeyColumn(stem, out keyColumn))
            {
                return;
            }

            try
            {
                IndexRebuildResult result = context.IndexRebuilder.RebuildIndexes(
                    directory,
                    new[] { new IndexRebuildRequest(actualFileName, keyColumn) });
                if (result != null && result.Failures != null && result.Failures.Count > 0 && context.Logger != null)
                {
                    foreach (IndexRebuildFailure failure in result.Failures)
                    {
                        context.Logger.Warning(
                            "Post-write index rebuild failed for '" + failure.DbfFileName + "': " + failure.Reason);
                    }
                }
            }
            catch (Exception ex)
            {
                if (context.Logger != null)
                {
                    context.Logger.Warning(
                        "Post-write index rebuild threw for '" + actualFileName + "': " + ex.Message);
                }
            }
        }
    }
}
