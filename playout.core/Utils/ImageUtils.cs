using System;

namespace OPOP.Core.Utils
{
    public static class ImageUtils
    {
        /// <summary>
        /// Convert RGBA byte array to BGRA in-place (returns a new array).
        /// </summary>
        public static byte[] RgbaToBgra(ReadOnlyMemory<byte> src, int width, int height)
        {
            int len = width * height * 4;
            if (src.Length < len) throw new ArgumentException("Source buffer too small", nameof(src));
            var outBuf = new byte[len];
            var s = src.Span;
            for (int i = 0; i < len; i += 4)
            {
                // RGBA -> BGRA
                outBuf[i + 0] = s[i + 2]; // B
                outBuf[i + 1] = s[i + 1]; // G
                outBuf[i + 2] = s[i + 0]; // R
                outBuf[i + 3] = s[i + 3]; // A
            }
            return outBuf;
        }
    }
}
