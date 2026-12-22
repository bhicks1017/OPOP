namespace OPOP.Core.Audio.Aac;

/// <summary>
/// Parses the tns_data_present flag and, if TNS data follows, the tns_data() payload
/// (ISO/IEC 14496-3 section 4.6.9.1 / Table 4.139) so the bitstream is correctly advanced
/// regardless of whether the filter itself is applied.
///
/// Applying the actual TNS spectral filter requires the ISO 14496-3 Table 4.142
/// (tns_tmp2_map) coefficient-inverse-quantization tables. Those are precise
/// per-coefficient lookup constants, and getting them even slightly wrong would silently
/// produce corrupted-but-plausible audio, which is worse than the explicit fallback this
/// decoder previously used. Rather than transcribe those tables from memory (risking
/// exactly that kind of silent numeric error - see the clean-room-transcription caution
/// in ScaleFactorBandOffsets/SpectralHuffman), this parses and skips tns_data() exactly
/// per the bit-width rules in the spec (no filter-coefficient semantics required to do
/// that correctly) and reports that the filter was ignored.
///
/// This mirrors the project's existing predictor_data_present strategy: consuming the
/// bits exactly keeps every later frame in the stream correctly synced (the actual
/// catastrophic failure mode previously seen - desync cascading into thousands of
/// unrelated Huffman decode failures for the rest of the track), at the cost of the
/// (typically subtle) TNS noise-shaping gain not being applied for the affected windows.
/// </summary>
public static class TnsData
{
    /// <summary>
    /// Parses tns_data_present and, if set, consumes the tns_data() payload bit-for-bit so
    /// decode stays in sync. Returns true if TNS data was present (and therefore ignored).
    /// </summary>
    public static bool ParseAndSkipIfPresent(BitReader reader, IcsInfo ics)
    {
        var tnsDataPresent = reader.ReadBit();
        if (!tnsDataPresent)
        {
            return false;
        }

        var isShort = ics.IsShortBlock;
        var numWindows = isShort ? 8 : 1;
        var nFiltBits = isShort ? 1 : 2;
        var lengthBits = isShort ? 4 : 6;
        var orderBits = isShort ? 3 : 5;

        for (var w = 0; w < numWindows; w++)
        {
            var nFilt = (int)reader.ReadBits(nFiltBits);
            if (nFilt == 0)
            {
                continue;
            }

            var coefRes = reader.ReadBit() ? 1 : 0;

            for (var filt = 0; filt < nFilt; filt++)
            {
                reader.SkipBits(lengthBits); // length[w][filt] - filter region length, not needed to stay in sync
                var order = (int)reader.ReadBits(orderBits);
                if (order == 0)
                {
                    continue;
                }

                reader.SkipBits(1); // direction[w][filt]
                var coefCompress = reader.ReadBit() ? 1 : 0;

                // ISO/IEC 14496-3 4.6.9.3: coefficient bit width depends on coef_res and
                // whether compression halves the resolution.
                var coefBits = coefRes + 3 - coefCompress;
                reader.SkipBits(coefBits * order); // coef[w][filt][0..order)
            }
        }

        return true;
    }
}
