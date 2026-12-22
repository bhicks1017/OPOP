using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>
/// AAC window sequence values (ISO/IEC 14496-3 Table 4.121).
/// </summary>
public enum WindowSequence
{
    OnlyLongSequence = 0,
    LongStartSequence = 1,
    EightShortSequence = 2,
    LongStopSequence = 3
}

/// <summary>
/// Parses the ics_info() syntactic element (ISO/IEC 14496-3 section 4.4.2.4) that precedes
/// section_data/scale_factor_data/spectral_data in a single_channel_element or the shared
/// portion of a channel_pair_element. Also derives the scalefactor band (sfb) layout used by
/// subsequent section/scale-factor/spectral decoding stages.
/// </summary>
public sealed class IcsInfo
{
    public WindowSequence WindowSequence { get; private set; }
    public bool WindowShape { get; private set; }
    public int MaxSfb { get; private set; }

    /// <summary>
    /// True if this frame set predictor_data_present but the (Main-profile-only) backward-adaptive
    /// prediction gain itself was not applied, since no predictor state machine is implemented.
    /// The bitstream bits were still consumed correctly to keep decode in sync; this flag exists
    /// purely for diagnostics/logging.
    /// </summary>
    public bool PredictorDataPresentIgnored { get; private set; }

    /// <summary>True for EightShortSequence; spectral data is organized into 8 short windows.</summary>
    public bool IsShortBlock => WindowSequence == WindowSequence.EightShortSequence;

    /// <summary>
    /// For short blocks: which of the 8 windows share scale factor bands with the previous window
    /// (scale_factor_grouping bit, true = merge with previous window into the same group).
    /// Length 8, index 0 is always considered a new group start.
    /// </summary>
    public bool[] ScaleFactorGrouping { get; private set; } = Array.Empty<bool>();

    /// <summary>Number of distinct window groups (1 for long blocks; 1-8 for short blocks).</summary>
    public int NumWindowGroups { get; private set; }

    /// <summary>Number of windows contributing to each group (sums to 8 for short blocks, 1 for long).</summary>
    public int[] WindowGroupLength { get; private set; } = Array.Empty<int>();

    /// <summary>
    /// Parses ics_info from the bitstream. <paramref name="commonWindow"/> indicates this call is
    /// for the shared ics_info of a channel_pair_element (predictor/ltp data is only present when
    /// not common_window, which this LC-only implementation does not need to parse further).
    /// </summary>
    public static IcsInfo Parse(BitReader reader, bool commonWindow, out string? errorMessage)
    {
        errorMessage = null;
        var info = new IcsInfo();

        // ics_reserved_bit
        reader.SkipBits(1);

        info.WindowSequence = (WindowSequence)reader.ReadBits(2);
        info.WindowShape = reader.ReadBit();

        if (info.IsShortBlock)
        {
            var maxSfbShort = (int)reader.ReadBits(4);
            info.MaxSfb = maxSfbShort;

            var grouping = new bool[8];
            grouping[0] = false; // window 0 always starts a new group
            for (var w = 1; w < 8; w++)
            {
                grouping[w] = reader.ReadBit();
            }

            info.ScaleFactorGrouping = grouping;
            (info.NumWindowGroups, info.WindowGroupLength) = ComputeWindowGroups(grouping);
        }
        else
        {
            var maxSfbLong = (int)reader.ReadBits(6);
            info.MaxSfb = maxSfbLong;
            info.NumWindowGroups = 1;
            info.WindowGroupLength = new[] { 1 };

            var predictorDataPresent = reader.ReadBit();
            if (predictorDataPresent)
            {
                // ISO/IEC 14496-3 4.4.2.4: predictor_data_present is NOT a Main-profile-only field -
                // it's always part of ics_info() syntax, and when set to 1 it is always followed by
                // predictor_reset (1 bit), an optional predictor_reset_group_number (5 bits), and
                // prediction_used[sfb] for sfb in [0, min(max_sfb, PRED_SFB_MAX)) (up to 40 bits).
                // Conformant AAC-LC streams should never set this bit (the backward-adaptive
                // predictor tool is restricted to Main profile), but some non-compliant/legacy
                // encoders do. Previously this was treated as an unconditional parse failure,
                // which needlessly kicked otherwise-decodable LC streams out to the ffmpeg
                // fallback. We can't apply the actual predictor (no predictor state machine is
                // implemented here), but we MUST still consume these exact bits or every bit
                // after this point in the frame - and every subsequent frame - desyncs and
                // corrupts decode entirely. Skipping them correctly keeps the stream in sync;
                // the only cost is that scale-factor bands with prediction_used[sfb]=true will
                // decode without the (generally negligible, rarely-used) predictive gain applied.
                const int predSfbMax = 40;

                var predictorReset = reader.ReadBit();
                if (predictorReset)
                {
                    reader.SkipBits(5); // predictor_reset_group_number
                }

                var predSfbCount = Math.Min(info.MaxSfb, predSfbMax);
                reader.SkipBits(predSfbCount); // prediction_used[sfb] for each band

                info.PredictorDataPresentIgnored = true;
            }
        }

        return info;
    }

    private static (int groups, int[] lengths) ComputeWindowGroups(bool[] grouping)
    {
        var lengths = new System.Collections.Generic.List<int>();
        var currentLength = 0;

        for (var w = 0; w < 8; w++)
        {
            if (w == 0 || !grouping[w])
            {
                if (currentLength > 0)
                {
                    lengths.Add(currentLength);
                }

                currentLength = 1;
            }
            else
            {
                currentLength++;
            }
        }

        if (currentLength > 0)
        {
            lengths.Add(currentLength);
        }

        return (lengths.Count, lengths.ToArray());
    }
}
