using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace CitechMcp.Core.Topology
{
    /// <summary>Best-effort owner identity read from a held lock file.</summary>
    public sealed class ProjectLockOwnerInfo
    {
        public ProjectLockOwnerInfo(string lockFilePath, int? ownerPid, string ownerTimestamp)
        {
            LockFilePath = lockFilePath;
            OwnerPid = ownerPid;
            OwnerTimestamp = ownerTimestamp;
        }

        public string LockFilePath { get; }

        public int? OwnerPid { get; }

        /// <summary>ISO-8601 UTC timestamp string written by the lock holder, or null when unreadable.</summary>
        public string OwnerTimestamp { get; }
    }

    /// <summary>
    /// Cross-process per-Project write lock: a lock file under
    /// <c>CitechMcp\locks\&lt;project&gt;.lock</c> opened with
    /// <see cref="FileShare.Read"/> for the whole mutating call.
    /// Acquisition is fail-fast (never queued): when another holder owns the
    /// file the open fails immediately and the caller reports the contention
    /// with best-effort owner pid/timestamp read from the lock file.
    /// The holder shares read access so contenders can read owner identity,
    /// but no other writer can open the file.
    /// </summary>
    public sealed class ProjectWriteLock : IDisposable
    {
        private readonly FileStream _stream;

        private ProjectWriteLock(FileStream stream, string lockFilePath)
        {
            _stream = stream;
            LockFilePath = lockFilePath;
        }

        public string LockFilePath { get; }

        public static string GetLockFilePath(string locksDirectory, string projectName)
        {
            return Path.Combine(locksDirectory, projectName.Trim() + ".lock");
        }

        /// <summary>
        /// Tries to acquire the lock. Returns null (and fills
        /// <paramref name="ownerInfo"/>) when the lock is already held.
        /// </summary>
        public static ProjectWriteLock TryAcquire(string locksDirectory, string projectName, out ProjectLockOwnerInfo ownerInfo)
        {
            ownerInfo = null;
            if (string.IsNullOrWhiteSpace(locksDirectory))
            {
                throw new ArgumentException("Locks directory is required.", nameof(locksDirectory));
            }

            if (string.IsNullOrWhiteSpace(projectName))
            {
                throw new ArgumentException("Project name is required.", nameof(projectName));
            }

            Directory.CreateDirectory(locksDirectory);
            string lockFilePath = GetLockFilePath(locksDirectory, projectName);
            FileStream stream;
            try
            {
                stream = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (IOException)
            {
                ownerInfo = ReadOwnerInfo(lockFilePath);
                return null;
            }

            try
            {
                stream.SetLength(0);
                stream.Seek(0, SeekOrigin.Begin);
                string identity =
                    "pid=" + System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + global::System.Environment.NewLine
                    + "timestamp=" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + global::System.Environment.NewLine
                    + "project=" + projectName.Trim() + global::System.Environment.NewLine;
                byte[] identityBytes = System.Text.Encoding.ASCII.GetBytes(identity);
                stream.Write(identityBytes, 0, identityBytes.Length);

                stream.Flush();
            }
            catch (IOException)
            {
                // The stream opened but identity could not be stamped; still
                // treat the held stream as the lock.
            }

            return new ProjectWriteLock(stream, lockFilePath);
        }

        /// <summary>Best-effort read of owner identity from a held lock file; never throws.</summary>
        public static ProjectLockOwnerInfo ReadOwnerInfo(string lockFilePath)
        {
            int? pid = null;
            string timestamp = null;
            try
            {
                using (FileStream stream = new FileStream(lockFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.StartsWith("pid=", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsed;
                            if (int.TryParse(line.Substring(4).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                            {
                                pid = parsed;
                            }
                        }
                        else if (line.StartsWith("timestamp=", StringComparison.OrdinalIgnoreCase))
                        {
                            timestamp = line.Substring("timestamp=".Length).Trim();
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Best-effort only: a held lock may be unreadable.
            }

            return new ProjectLockOwnerInfo(lockFilePath, pid, timestamp);
        }

        public void Dispose()
        {
            try
            {
                _stream.Dispose();
            }
            catch (Exception)
            {
                // Releasing the lock is best-effort; the OS reclaims the handle on exit.
            }
        }
    }
}

