using System;
using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Compositor composes main frame, overlays and picture-in-picture frames into a final RGBA buffer.
    /// </summary>
    public interface ICompositor : IDisposable
    {
        /// <summary>
        /// Compose a frame from main RGBA buffer and optional overlay/PiP buffers.
        /// Returns an owned byte[] containing RGBA pixels of size width*height*4.
        /// </summary>
        byte[] ComposeFrame(ReadOnlyMemory<byte> mainRgba, int mainWidth, int mainHeight,
                            ReadOnlyMemory<byte>? overlayRgba, int overlayWidth, int overlayHeight,
                            ReadOnlyMemory<byte>? pipRgba, int pipWidth, int pipHeight,
                            int outputWidth, int outputHeight);
    }
}
