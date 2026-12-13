using System.Runtime.CompilerServices;

// The Server-side Runtime adapter (ticket #31) takes its Snapshot Backup
// of citect.ini through the same Core SnapshotBackupStore the DBF/gated
// writers use, so the store's #5 naming/retention rules stay single-sourced.
[assembly: InternalsVisibleTo("CitechMcp.Server")]
// Ticket #60: PackCompileToolTests verify ProjectIndexHelper.TryGetKeyColumn directly.
[assembly: InternalsVisibleTo("CitechMcp.Tests")]
