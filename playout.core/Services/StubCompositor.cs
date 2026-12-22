using System;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class StubCompositor : ICompositor
    {
        public void Dispose() { }

        public byte[] ComposeFrame(ReadOnlyMemory<byte> mainRgba, int mainWidth, int mainHeight,
            ReadOnlyMemory<byte>? overlayRgba, int overlayWidth, int overlayHeight,
            ReadOnlyMemory<byte>? pipRgba, int pipWidth, int pipHeight,
            int outputWidth, int outputHeight)
        {
            // Naive implementation: if main size matches output, copy main; otherwise produce blank frame
            int outSize = outputWidth * outputHeight * 4;
            var result = new byte[outSize];

            if (mainWidth == outputWidth && mainHeight == outputHeight && mainRgba.Length == outSize)
            {
                // Copy from ReadOnlyMemory<byte> via its Span
                mainRgba.Span.CopyTo(result);
            }
            else
            {
                // leave black/transparent
            }

            // Overlay and PiP are ignored in stub. Real compositor would blend pixels.
            return result;
        }
    }
}
