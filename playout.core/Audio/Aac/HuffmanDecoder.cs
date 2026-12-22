using System;

namespace OPOP.Core.Audio.Aac;

/// <summary>
/// Generic MSB-first canonical/prefix Huffman decoder used for both the scale-factor
/// table (<see cref="ScaleFactorHuffman"/>) and the per-codebook spectral tables
/// (<see cref="SpectralHuffman"/>). Also implements the ESC_CB (codebook 11) escape
/// magnitude decoding procedure (ISO/IEC 14496-3 4.6.3.3), which is a deterministic
/// bit-counting algorithm rather than a tabulated codeword and is therefore safe to
/// implement directly from the spec/reference-decoder description.
/// </summary>
public static class HuffmanDecoder
{
    private const int MaxCodeLengthBits = 32;

    /// <summary>Decodes one differential scale factor value using <see cref="ScaleFactorHuffman.Entries"/>.</summary>
    public static int DecodeScaleFactorDelta(BitReader reader)
    {
        if (ScaleFactorHuffman.Entries.Length == 0)
        {
            throw new HuffmanDecodeException("ScaleFactorHuffman.Entries is empty; table has not been populated yet.");
        }

        uint code = 0;
        var length = 0;
        while (length < MaxCodeLengthBits)
        {
            code = (code << 1) | (reader.ReadBit() ? 1u : 0u);
            length++;

            foreach (var entry in ScaleFactorHuffman.Entries)
            {
                if (entry.Length == length && entry.Code == code)
                {
                    return entry.Value - 60;
                }
            }
        }

        throw new HuffmanDecodeException(
            "Failed to decode scale_factor Huffman codeword (ScaleFactorHuffman.Entries is incomplete, or the bitstream is desynced).");
    }

    /// <summary>
    /// Decodes one spectral Huffman codeword tuple for the given codebook index (1-11),
    /// applying explicit sign bits and ESC_CB escape magnitudes where required.
    /// </summary>
    public static int[] DecodeSpectralTuple(BitReader reader, int codebookIndex)
    {
        if (codebookIndex <= 0 || codebookIndex >= SpectralCodebookInfo.Codebooks.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(codebookIndex));
        }

        var table = SpectralHuffman.Tables[codebookIndex];
        if (table == null || table.Length == 0)
        {
            throw new HuffmanDecodeException(
                $"SpectralHuffman.Tables[{codebookIndex}] has not been populated yet; cannot decode this codebook's spectral data.");
        }

        var match = DecodeFromTable(reader, table, codebookIndex);
        var info = SpectralCodebookInfo.Codebooks[codebookIndex];
        var values = (int[])match.Values.Clone();

        if (SpectralCodebookInfo.RequiresExplicitSignBits(codebookIndex))
        {
            for (var i = 0; i < values.Length; i++)
            {
                if (values[i] != 0 && reader.ReadBit())
                {
                    values[i] = -values[i];
                }
            }
        }

        if (info.UsesEscape)
        {
            for (var i = 0; i < values.Length; i++)
            {
                if (Math.Abs(values[i]) == info.LargestAbsoluteValue)
                {
                    var magnitude = DecodeEscapeMagnitude(reader);
                    values[i] = values[i] < 0 ? -magnitude : magnitude;
                }
            }
        }

        return values;
    }

    private static HuffmanCode DecodeFromTable(BitReader reader, HuffmanCode[] table, int codebookIndex)
    {
        uint code = 0;
        var length = 0;
        while (length < MaxCodeLengthBits)
        {
            code = (code << 1) | (reader.ReadBit() ? 1u : 0u);
            length++;

            foreach (var entry in table)
            {
                if (entry.Length == length && entry.Code == code)
                {
                    return entry;
                }
            }
        }

        throw new HuffmanDecodeException($"Failed to decode spectral Huffman codeword (table incomplete or bitstream desync). codebook={codebookIndex}");
    }

    /// <summary>
    /// ESC_CB escape-magnitude procedure (ISO/IEC 14496-3 4.6.3.3): count consecutive
    /// 1-bits (starting the exponent at 4) terminated by a 0-bit, then read that many
    /// bits as the offset. magnitude = offset + 2^exponent.
    /// </summary>
    private static int DecodeEscapeMagnitude(BitReader reader)
    {
        var exponent = 4;
        while (reader.ReadBit())
        {
            exponent++;
            if (exponent > 20)
            {
                throw new HuffmanDecodeException("ESC_CB escape sequence exceeded 20 bits (likely bitstream desync).");
            }
        }

        var offset = (int)reader.ReadBits(exponent);
        return offset + (1 << exponent);
    }
}
