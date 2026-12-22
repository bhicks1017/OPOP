using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>
/// Decodes spectral_data() (ISO/IEC 14496-3 section 4.4.2.8) and applies inverse
/// quantization (section 4.6.3.3) to produce dequantized real-valued spectral
/// coefficients for one channel's single window (long: 1024 coefficients; short:
/// 128 coefficients per window, grouped by <see cref="IcsInfo.WindowGroupLength"/>).
/// </summary>
public static class SpectralData
{
    /// <summary>
    /// Decodes and dequantizes one window group's full coefficient array (length 1024
    /// for long blocks, or 128 * windowGroupLength for short-block groups sharing scale
    /// factors but each window still carrying its own spectral_data).
    /// </summary>
    public static float[][] DecodeGroup(
        BitReader reader,
        IcsInfo ics,
        SectionData sections,
        ScaleFactorData scaleFactors,
        int groupIndex,
        int[] sfbOffsets)
    {
        var windowLength = ics.IsShortBlock ? 128 : 1024;
        var windowsInGroup = ics.WindowGroupLength[groupIndex];
        var coefficients = new float[windowsInGroup][];
        for (var w = 0; w < windowsInGroup; w++)
        {
            coefficients[w] = new float[windowLength];
        }

        for (var sfb = 0; sfb < ics.MaxSfb; sfb++)
        {
            var cb = sections.CodebookPerSfb[groupIndex][sfb];
            var start = sfbOffsets[sfb];
            var end = sfbOffsets[sfb + 1];
            var width = end - start;

            if (cb == UnsupportedCodebooks.ZeroHcb)
            {
                continue; // already zero-initialized
            }

            var scale = scaleFactors.ScaleFactors[groupIndex][sfb];
            var info = SpectralCodebookInfo.Codebooks[cb];
            var dimension = info.Dimension;

            for (var w = 0; w < windowsInGroup; w++)
            {
                var pos = start;
                while (pos < end)
                {
                    var tuple = HuffmanDecoder.DecodeSpectralTuple(reader, cb);
                    var take = Math.Min(dimension, end - pos);
                    for (var i = 0; i < take; i++)
                    {
                        coefficients[w][pos + i] = Dequantize(tuple[i], scale);
                    }

                    pos += dimension;
                }

                _ = width; // width retained for clarity/documentation of sfb span
            }
        }

        return coefficients;
    }

    /// <summary>
    /// Inverse quantization formula (ISO/IEC 14496-3 4.6.3.3):
    /// x = sign(q) * |q|^(4/3) * 2^((scalefactor - 100) / 4)
    /// </summary>
    private static float Dequantize(int quantized, int scaleFactor)
    {
        if (quantized == 0)
        {
            return 0f;
        }

        var sign = Math.Sign(quantized);
        var magnitude = Math.Abs((double)quantized);
        var value = Math.Pow(magnitude, 4.0 / 3.0) * Math.Pow(2.0, (scaleFactor - 100) / 4.0);
        return (float)(sign * value);
    }
}
