using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Audio processing utilities: normalize, auto-level, apply gain.
    /// Real implementations should use audio libraries (NAudio/FFmpeg) to process files or buffers.
    /// </summary>
    public interface IAudioProcessor
    {
        /// <summary>
        /// Normalize audio in the input file and write to output path. Returns output path.
        /// </summary>
        Task<string> NormalizeAsync(string inputPath, string outputPath, float targetLevelDb = -20.0f);

        /// <summary>
        /// Apply automatic leveling (compression/limiting) to input and produce output file.
        /// </summary>
        Task<string> AutoLevelAsync(string inputPath, string outputPath);
    }
}
