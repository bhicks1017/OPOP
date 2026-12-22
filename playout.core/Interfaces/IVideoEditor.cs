using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Video editing operations (trim, stretch/fit, concat, transcode).
    /// Implementations may call FFmpeg or other libraries.
    /// </summary>
    public interface IVideoEditor
    {
        /// <summary>
        /// Trim input to a new file starting at startSeconds for durationSeconds.
        /// Returns the output file path.
        /// </summary>
        Task<string> TrimAsync(string inputPath, double startSeconds, double durationSeconds);

        /// <summary>
        /// Stretch or letterbox the input to match the target resolution and return an output file path.
        /// </summary>
        Task<string> StretchToFitAsync(string inputPath, int targetWidth, int targetHeight, bool preserveAspectRatio = true);

        /// <summary>
        /// Crop the input using source-space coordinates and then scale to target output resolution.
        /// </summary>
        Task<string> CropAndStretchAsync(
            string inputPath,
            int cropX,
            int cropY,
            int cropWidth,
            int cropHeight,
            int targetWidth,
            int targetHeight);

        /// <summary>
        /// Concatenate multiple inputs into one output file (paths in order).
        /// </summary>
        Task<string> ConcatAsync(string[] inputPaths);
    }
}
