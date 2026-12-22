using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>AAC raw_data_block syntactic element IDs (ISO/IEC 14496-3 Table 4.70, id_syn_ele).</summary>
public enum SyntacticElement
{
    SingleChannelElement = 0,
    ChannelPairElement = 1,
    CouplingChannelElement = 2,
    LowFrequencyEffectsElement = 3,
    DataStreamElement = 4,
    ProgramConfigElement = 5,
    FillElement = 6,
    EndOfFrame = 7
}

/// <summary>
/// One decoded channel's dequantized spectral coefficients, organized by window
/// (length 1 for long blocks, length 8 for short blocks) ready for IMDCT/overlap-add.
/// </summary>
public sealed class ChannelSpectrum
{
    public IcsInfo Ics { get; }
    public float[][] Windows { get; }

    /// <summary>
    /// True if this channel's tns_data_present was set (TNS noise-shaping filter data
    /// present) but the filter itself was not applied - see <see cref="TnsData"/>.
    /// Exposed purely for one-time diagnostic logging by callers.
    /// </summary>
    public bool TnsDataPresentIgnored { get; }

    public ChannelSpectrum(IcsInfo ics, float[][] windows, bool tnsDataPresentIgnored = false)
    {
        Ics = ics;
        Windows = windows;
        TnsDataPresentIgnored = tnsDataPresentIgnored;
    }
}

/// <summary>
/// Parses a single_channel_element() or the shared/per-channel portion of a
/// channel_pair_element() (ISO/IEC 14496-3 section 4.4.2) for AAC-LC: individual
///_channel_stream() -> global_gain, ics_info, section_data, scale_factor_data,
/// pulse (none for LC default)/tns_data_present check, gain_control (not supported,
/// must be absent)/spectral_data -> dequantized coefficients per window.
/// </summary>
public static class ChannelElementParser
{
    public static ChannelSpectrum ParseIndividualChannelStream(
        BitReader reader,
        bool commonWindow,
        int samplingFrequencyIndex,
        IcsInfo? sharedIcs = null)
    {
        var globalGain = (int)reader.ReadBits(8);

        var ics = sharedIcs;
        if (ics == null)
        {
            ics = IcsInfo.Parse(reader, commonWindow, out var icsError);
            if (icsError != null)
            {
                throw new NotSupportedException(icsError);
            }
        }

        var sections = SectionData.Parse(reader, ics);
        var scaleFactors = ScaleFactorData.Parse(reader, ics, sections, globalGain);

        // pulse_data_present
        if (reader.ReadBit())
        {
            throw new NotSupportedException("pulse_data_present is set; pulse coding is not supported by this AAC-LC decoder.");
        }

        var tnsIgnored = TnsData.ParseAndSkipIfPresent(reader, ics);

        // gain_control_data_present (SSR-only in the base profile; must be 0 for LC).
        if (reader.ReadBit())
        {
            throw new NotSupportedException("gain_control_data_present is set; this is an SSR-profile feature not supported here.");
        }

        var sfbOffsets = ScaleFactorBandOffsets.Get(samplingFrequencyIndex, ics.IsShortBlock);

        var windowCount = ics.IsShortBlock ? 8 : 1;
        var windows = new float[windowCount][];
        var windowCursor = 0;

        for (var g = 0; g < ics.NumWindowGroups; g++)
        {
            var groupCoefficients = SpectralData.DecodeGroup(reader, ics, sections, scaleFactors, g, sfbOffsets);
            foreach (var windowCoeffs in groupCoefficients)
            {
                windows[windowCursor++] = windowCoeffs;
            }
        }

        return new ChannelSpectrum(ics, windows, tnsIgnored);
    }
}
