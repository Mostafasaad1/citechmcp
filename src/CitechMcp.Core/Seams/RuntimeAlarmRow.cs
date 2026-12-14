namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// One live **Alarm** row as enumerated over CtAPI
    /// (<c>ctFindFirst(h, "Alarm", filter)</c> + <c>ctFindNext</c> +
    /// <c>ctGetProperty(DBTYPE_STR)</c>, Issue #73 / ADR-0024 Phase-0
    /// Spike Probe 1): every Spike-verified `Alarm` field is read as a
    /// string (all 40 fields on the `Alarm` table are STR, numeric fields
    /// included — `CATEGORY=60`, `STATENUMERIC=161` arrive as text).
    /// A property whose <c>ctGetProperty</c> call fails (e.g. status 348,
    /// property not found on this table) stays null — individual fields
    /// are skipped, never fatal to the row. Derived state
    /// (<c>active</c>/<c>disabled</c>/<c>acknowledged</c>) is computed by
    /// the Core runtime service from <see cref="State"/> +
    /// <see cref="StateNumericRaw"/> and documented there; this DTO is
    /// the raw seam payload only.
    /// </summary>
    public sealed class RuntimeAlarmRow
    {
        public string Tag { get; set; }

        public string Name { get; set; }

        public string Desc { get; set; }

        public string State { get; set; }

        /// <summary><c>CATEGORY</c> verbatim string (e.g. <c>"60"</c>).</summary>
        public string Category { get; set; }

        /// <summary><c>PRIORITY</c> verbatim string.</summary>
        public string Priority { get; set; }

        public string Cluster { get; set; }

        public string Area { get; set; }

        public string Equipment { get; set; }

        /// <summary><c>ALARMTYPE</c>: Digital | Analog | Advanced (spike vocabulary).</summary>
        public string AlarmType { get; set; }

        /// <summary><c>VALUE</c> verbatim (analog rows; empty on digital rows).</summary>
        public string Value { get; set; }

        public string High { get; set; }

        public string Low { get; set; }

        public string HighHigh { get; set; }

        public string LowLow { get; set; }

        public string Time { get; set; }

        public string Date { get; set; }

        public string AlmComment { get; set; }

        public string StateDesc { get; set; }

        /// <summary><c>STATENUMERIC</c> verbatim string (e.g. <c>"161"</c> unack ON, <c>"209"</c> acked ON, <c>"430"</c> analog HIGH HIGH unack).</summary>
        public string StateNumericRaw { get; set; }

        /// <summary><c>RECNO</c> verbatim string.</summary>
        public string RecNo { get; set; }
    }

    /// <summary>
    /// One raw historical trend sample as enumerated over CtAPI
    /// (Issue #73 / ADR-0024 Phase-0 Spike Probe 3): the 8-arg
    /// `TRNQUERY` search returns newest-first rows with `DATETIME`
    /// (seconds since 1970 UTC), `MSECONDS` (0–999), `VALUE` and
    /// `QUALITY` (bitfield), all read via `ctGetProperty(DBTYPE_STR)`.
    /// This DTO carries the adapter-parsed epoch/millisecond integers
    /// plus the verbatim `VALUE`/`QUALITY` strings; the Core runtime
    /// service owns timestamp construction, client-side ascending sort,
    /// window clipping, QUALITY decode, and summary statistics.
    /// Rows whose `DATETIME`/`MSECONDS` cannot be read are skipped by
    /// the adapter and never reach this DTO.
    /// </summary>
    public sealed class RuntimeTrendSampleRaw
    {
        /// <summary>`DATETIME`: seconds since 1970 UTC.</summary>
        public long DateTimeSeconds { get; set; }

        /// <summary>`MSECONDS`: millisecond component (0–999).</summary>
        public int MSeconds { get; set; }

        /// <summary>`VALUE` verbatim string (may be forms like <c>"6.406445605e-014"</c>/<c>"0."</c> on bad samples).</summary>
        public string ValueRaw { get; set; }

        /// <summary>`QUALITY` verbatim string (bitfield: bits 0–3 value type, 4–7 value quality, 8–11 last-value quality, bit 12 partial).</summary>
        public string QualityRaw { get; set; }
    }
}
