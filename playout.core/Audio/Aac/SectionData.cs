using System.Collections.Generic;

namespace OPOP.Core.Audio.Aac;

/// <summary>
/// Per-scalefactor-band Huffman codebook assignment for one channel's spectral data,
/// decoded from section_data() (ISO/IEC 14496-3 section 4.4.2.5). Indexed as
/// [windowGroup][sfb].
/// </summary>
public sealed class SectionData
{
    public int[][] CodebookPerSfb { get; }

    public SectionData(int[][] codebookPerSfb)
    {
        CodebookPerSfb = codebookPerSfb;
    }

    /// <summary>Parses section_data() for all window groups given ics_info layout.</summary>
    public static SectionData Parse(BitReader reader, IcsInfo ics)
    {
        var sectLenBits = ics.IsShortBlock ? 3 : 5;
        var sectEscVal = ics.IsShortBlock ? 7 : 31;

        var result = new int[ics.NumWindowGroups][];

        for (var g = 0; g < ics.NumWindowGroups; g++)
        {
            var sfbCb = new int[ics.MaxSfb];
            var k = 0;

            while (k < ics.MaxSfb)
            {
                var sectCb = (int)reader.ReadBits(4);

                var sectLen = 0;
                int sectLenIncr;
                do
                {
                    sectLenIncr = (int)reader.ReadBits(sectLenBits);
                    sectLen += sectLenIncr;
                } while (sectLenIncr == sectEscVal);

                for (var i = 0; i < sectLen && k < ics.MaxSfb; i++, k++)
                {
                    sfbCb[k] = sectCb;
                }
            }

            result[g] = sfbCb;
        }

        return new SectionData(result);
    }
}
