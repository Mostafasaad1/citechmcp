namespace CitechMcp.Core.Seams
{
    /// <summary>One discovered <b>Starter Project</b> archive (<c>.ctz</c>) on the host.</summary>
    public sealed class StarterProject
    {
        public StarterProject(string name, string fullPath)
        {
            Name = name;
            FullPath = fullPath;
        }

        /// <summary>Archive file name without the <c>.ctz</c> extension (for example <c>Tab_Style_1_HD1080_titlebar</c>).</summary>
        public string Name { get; }

        /// <summary>Full filesystem path of the <c>.ctz</c> archive.</summary>
        public string FullPath { get; }
    }
}
