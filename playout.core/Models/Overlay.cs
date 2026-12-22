using System;

namespace OPOP.Core.Models
{
    public class Overlay
    {
        /// <summary>
        /// Path to overlay image (png with alpha recommended)
        /// </summary>
        public string ImagePath { get; set; } = string.Empty;

        /// <summary>
        /// X position in pixels or normalized (implementation-dependent)
        /// </summary>
        public double X { get; set; }

        /// <summary>
        /// Y position in pixels or normalized (implementation-dependent)
        /// </summary>
        public double Y { get; set; }

        /// <summary>
        /// Scale factor (1.0 = original)
        /// </summary>
        public double Scale { get; set; } = 1.0;

        /// <summary>
        /// Opacity 0.0 - 1.0
        /// </summary>
        public double Opacity { get; set; } = 1.0;

        /// <summary>
        /// Z-order (higher on top)
        /// </summary>
        public int ZIndex { get; set; }

        /// <summary>
        /// Whether overlay is visible
        /// </summary>
        public bool Visible { get; set; } = true;
    }
}
