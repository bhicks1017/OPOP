using System;

namespace OPOP.Core.Models
{
    /// <summary>
    /// Global output encoding preferences (frame rate and bitrate) applied to
    /// all outputs (NDI, RTMP, etc.) started by the server.
    /// </summary>
    public class OutputEncodingSettings
    {
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public int FrameRate { get; set; } = 30;
        public int VideoBitrateKbps { get; set; } = 6000;
    }
}
