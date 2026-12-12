using System;
using System.IO;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Production <see cref="ICitectIniStore"/> over the real file system
    /// (ticket #37): path resolution via <see cref="CitectIniPathResolver"/>
    /// (or an injected resolver delegate), reads, and atomic writes
    /// (temp-file + swap in the ini's own directory, mirroring the Core
    /// writers). Lifted verbatim from the Server runtime lane's former
    /// file store with zero behavior change.
    /// </summary>
    public sealed class FileCitectIniStore : ICitectIniStore
    {
        private readonly Func<string> _iniPathResolver;

        public FileCitectIniStore(ICitectHostEnvironment hostEnvironment)
            : this(delegate
            {
                // Production resolution (real registry tier included) via the
                // one-argument resolver; a null host environment resolves to
                // null without touching disk or registry (clean default for
                // contexts built with no host, e.g. pre-seam tests).
                return hostEnvironment == null
                    ? null
                    : CitectIniPathResolver.ResolveDefaultIniPath(hostEnvironment);
            })
        {
        }

        public FileCitectIniStore(ICitectHostEnvironment hostEnvironment, Func<string> registryDefaultIniPathProvider)
            : this(delegate { return CitectIniPathResolver.ResolveDefaultIniPath(hostEnvironment, registryDefaultIniPathProvider); })
        {
        }

        public FileCitectIniStore(Func<string> iniPathResolver)
        {
            _iniPathResolver = iniPathResolver;
        }

        public string ResolveIniPath()
        {
            return _iniPathResolver != null ? _iniPathResolver() : null;
        }

        public bool Exists(string path)
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        public byte[] ReadAllBytes(string path)
        {
            return File.ReadAllBytes(path);
        }

        public void WriteAllBytesAtomic(string path, byte[] bytes)
        {
            string directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = ".";
            }

            string tempPath = Path.Combine(
                directory,
                Path.GetFileName(path) + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, null);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup; the swapped target is already durable.
                }
            }
        }
    }
}
