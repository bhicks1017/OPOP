namespace OPOP.Core.Audio.Aac;

/// <summary>AAC spectral codebooks reserved for intensity/noise coding (not supported by this LC decoder).</summary>
public static class UnsupportedCodebooks
{
    public const int ZeroHcb = 0;
    public const int NoiseHcb = 13;
    public const int IntensityHcb2 = 14;
    public const int IntensityHcb1 = 15;
}

/// <summary>
/// Decodes scale_factor_data() (ISO/IEC 14496-3 section 4.4.2.6): one differential
/// scale factor per scalefactor band whose assigned codebook is non-zero. The first
/// coded value in a channel is the absolute starting scale factor (typically seeded
/// from global_gain by the caller); subsequent values are DPCM deltas relative to the
/// previous coded scalefactor.
/// </summary>
public sealed class ScaleFactorData
{
    public int[][] ScaleFactors { get; }

    public ScaleFactorData(int[][] scaleFactors)
    {
        ScaleFactors = scaleFactors;
    }

    public static ScaleFactorData Parse(BitReader reader, IcsInfo ics, SectionData sections, int globalGain)
    {
        var result = new int[ics.NumWindowGroups][];
        var running = globalGain;
        var haveFirst = false;

        for (var g = 0; g < ics.NumWindowGroups; g++)
        {
            var sfValues = new int[ics.MaxSfb];

            for (var sfb = 0; sfb < ics.MaxSfb; sfb++)
            {
                var cb = sections.CodebookPerSfb[g][sfb];

                if (cb == UnsupportedCodebooks.ZeroHcb)
                {
                    sfValues[sfb] = 0;
                    continue;
                }

                if (cb == UnsupportedCodebooks.NoiseHcb || cb == UnsupportedCodebooks.IntensityHcb1 ||
                    cb == UnsupportedCodebooks.IntensityHcb2)
                {
                    throw new System.NotSupportedException(
                        $"Scalefactor band codebook {cb} (noise/intensity stereo coding) is not supported by the AAC-LC-only decoder.");
                }

                if (!haveFirst)
                {
                    running = globalGain;
                    haveFirst = true;
                }

                running += HuffmanDecoder.DecodeScaleFactorDelta(reader);
                sfValues[sfb] = running;
            }

            result[g] = sfValues;
        }

        return new ScaleFactorData(result);
    }
}
