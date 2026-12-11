using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// Production <see cref="ICitectRegistryReader"/> over the real Windows
    /// Registry. Citect SCADA 2018 is a 32-bit product, so its keys live in
    /// the WOW6432Node view when read from a 64-bit process; reading through
    /// the explicit <see cref="RegistryView.Registry32"/> hive (with a
    /// Registry64 fallback) finds them from any process bitness. All reads
    /// are best-effort: failures yield partial or empty info, never throw.
    /// </summary>
    public sealed class WindowsCitectRegistryReader : ICitectRegistryReader
    {
        private const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string ScadaInstallsKeyPath = @"SOFTWARE\Citect\SCADA Installs";

        public CitectRegistryInfo GetCitectScadaInfo()
        {
            CitectRegistryInfo info = new CitectRegistryInfo();

            foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                try
                {
                    ReadUninstallEntry(view, info);
                    ReadScadaInstallsEntry(view, info);
                    if (!string.IsNullOrWhiteSpace(info.InstallLocation) && !string.IsNullOrWhiteSpace(info.BinFolder))
                    {
                        break;
                    }
                }
                catch
                {
                    // Best-effort registry reads only; a failure means "not found".
                }
            }

            return info;
        }

        private static void ReadUninstallEntry(RegistryView view, CitectRegistryInfo info)
        {
            using (RegistryKey hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
            using (RegistryKey uninstall = hive.OpenSubKey(UninstallKeyPath))
            {
                if (uninstall == null)
                {
                    return;
                }

                foreach (string subKeyName in uninstall.GetSubKeyNames())
                {
                    using (RegistryKey entry = uninstall.OpenSubKey(subKeyName))
                    {
                        string displayName = entry == null ? null : entry.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName)
                            || displayName.IndexOf("Citect SCADA", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(info.InstallLocation))
                        {
                            info.InstallLocation = entry.GetValue("InstallLocation") as string;
                        }

                        if (string.IsNullOrWhiteSpace(info.DisplayVersion))
                        {
                            info.DisplayVersion = entry.GetValue("DisplayVersion") as string;
                        }
                    }
                }
            }
        }

        private static void ReadScadaInstallsEntry(RegistryView view, CitectRegistryInfo info)
        {
            using (RegistryKey hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
            using (RegistryKey installs = hive.OpenSubKey(ScadaInstallsKeyPath))
            {
                if (installs == null)
                {
                    return;
                }

                List<string> versionKeys = new List<string>(installs.GetSubKeyNames());
                versionKeys.Sort(StringComparer.OrdinalIgnoreCase);

                string preferred = null;
                foreach (string candidate in versionKeys)
                {
                    if (candidate.IndexOf("8.20", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        preferred = candidate;
                        break;
                    }
                }

                string chosen = preferred ?? (versionKeys.Count > 0 ? versionKeys[versionKeys.Count - 1] : null);
                if (chosen == null)
                {
                    return;
                }

                using (RegistryKey entry = installs.OpenSubKey(chosen))
                {
                    if (entry == null)
                    {
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(info.VersionKey))
                    {
                        info.VersionKey = chosen;
                    }

                    if (string.IsNullOrWhiteSpace(info.BinFolder))
                    {
                        info.BinFolder = entry.GetValue("BinFolder") as string;
                    }

                    if (string.IsNullOrWhiteSpace(info.DefaultIniPath))
                    {
                        info.DefaultIniPath = entry.GetValue("DefaultINIPath") as string;
                    }
                }
            }
        }
    }
}
