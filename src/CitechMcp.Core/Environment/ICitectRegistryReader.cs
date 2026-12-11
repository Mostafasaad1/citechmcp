namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// Everything the Windows Registry says about the local Citect SCADA
    /// 2018 install: the Uninstall entry and the
    /// <c>HKLM\SOFTWARE\Citect\SCADA Installs\&lt;version&gt;</c> keys.
    /// Any field may be null when the corresponding value is absent.
    /// </summary>
    public sealed class CitectRegistryInfo
    {
        /// <summary><c>InstallLocation</c> of the Citect SCADA 2018 R2 Uninstall entry.</summary>
        public string InstallLocation { get; set; }

        /// <summary><c>DisplayVersion</c> of the Uninstall entry (for example <c>8.20.0000</c>).</summary>
        public string DisplayVersion { get; set; }

        /// <summary>Subkey name under <c>Citect\SCADA Installs</c> (for example <c>8.20</c>).</summary>
        public string VersionKey { get; set; }

        /// <summary><c>BinFolder</c> value of the SCADA Installs entry.</summary>
        public string BinFolder { get; set; }

        /// <summary><c>DefaultINIPath</c> value of the SCADA Installs entry (the <c>citect.ini</c> location).</summary>
        public string DefaultIniPath { get; set; }
    }

    /// <summary>
    /// Registry-reading seam for the environment resolver. Unit tests
    /// inject a fake so precedence tiers are exercised without touching
    /// the real Windows Registry; production uses
    /// <see cref="WindowsCitectRegistryReader"/>.
    /// </summary>
    public interface ICitectRegistryReader
    {
        /// <summary>Best-effort read of the local Citect SCADA 2018 registry entries; never throws.</summary>
        CitectRegistryInfo GetCitectScadaInfo();
    }
}
