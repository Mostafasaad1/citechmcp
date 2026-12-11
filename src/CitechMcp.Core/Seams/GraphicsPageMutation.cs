using System.Collections.Generic;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// One mutation applied to an object on a <b>Graphics Page</b>. The
    /// closed V1 operation allow-list and property set are defined by the
    /// Graphics Builder engine in a later ticket; this foundation type
    /// only carries the operation name, the target <b>AN</b> (when editing
    /// an existing object), and opaque property values across the seam.
    /// </summary>
    public sealed class GraphicsPageMutation
    {
        public GraphicsPageMutation()
        {
            Properties = new Dictionary<string, object>();
        }

        /// <summary>Operation name, for example placing a <b>Genie</b> or setting a property.</summary>
        public string Operation { get; set; }

        /// <summary>Target <b>AN</b> for edits to an existing object; null when creating a new object.</summary>
        public int? AnimationNumber { get; set; }

        public IReadOnlyDictionary<string, object> Properties { get; set; }
    }
}
