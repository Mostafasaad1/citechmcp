# 13: Backup lifecycle: list & restore

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/13](https://github.com/Mostafasaad1/citechmcp/issues/13)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** Complete **Snapshot Backup** lifecycle: unified listing of per-file backups grouped by the operation that took them, 20-per-file retention, and single-file restore that is itself a guarded write — finishing the backup scheme every earlier write ticket already takes snapshots under.  
**Blocked by:** #5  
**Status:** ready-for-agent

- [ ] `list_backups` returns table and page entries with `backup_id`, `operation_id`, kind, source name, timestamp, and size, grouped visibly by operation
- [ ] Only the latest 20 snapshots per source file are kept; pruning happens when a new backup is taken
- [ ] `restore_backup` restores exactly one file by an id obtained from listing; separators or traversal in ids never reach the filesystem
- [ ] DBF restore runs under **Studio Lockout** with a pre-restore snapshot and stale `.ndx` invalidation; page restore goes through the Builder session (fake-bridge proven here, live re-verified in hardening)
- [ ] Restore never deletes other backups, and a restore that fails validation leaves the target untouched
