namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// A single object placed on a <b>Graphics Page</b>, addressed by its
    /// stateless <b>AN (Animation Number)</b> handle.
    /// </summary>
    public sealed class GraphicsPageObject
    {
        public string ProjectName { get; set; }

        public string PageName { get; set; }

        /// <summary>The stable <b>AN</b> assigned by Graphics Builder to this object.</summary>
        public int AnimationNumber { get; set; }

        /// <summary>Object kind as reported by Graphics Builder (for example a <b>Genie</b>, <b>Symbol</b>, or <b>Primitive</b>).</summary>
        public string ObjectType { get; set; }
    }
}
