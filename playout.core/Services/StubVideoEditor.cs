using System;
using System.IO;
using System.Threading.Tasks;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class StubVideoEditor : IVideoEditor
    {
        public Task<string> TrimAsync(string inputPath, double startSeconds, double durationSeconds)
        {
            // stub: return a copy path indicating trimmed file
            var outPath = Path.Combine(Path.GetDirectoryName(inputPath) ?? "", Path.GetFileNameWithoutExtension(inputPath) + $"_trim_{(int)startSeconds}_{(int)durationSeconds}" + Path.GetExtension(inputPath));
            File.Copy(inputPath, outPath, true);
            return Task.FromResult(outPath);
        }

        public Task<string> StretchToFitAsync(string inputPath, int targetWidth, int targetHeight, bool preserveAspectRatio = true)
        {
            // stub: return input path suffixed to indicate stretch (no real processing)
            var outPath = Path.Combine(Path.GetDirectoryName(inputPath) ?? "", Path.GetFileNameWithoutExtension(inputPath) + $"_stretch_{targetWidth}x{targetHeight}" + Path.GetExtension(inputPath));
            File.Copy(inputPath, outPath, true);
            return Task.FromResult(outPath);
        }

        public Task<string> CropAndStretchAsync(string inputPath, int cropX, int cropY, int cropWidth, int cropHeight, int targetWidth, int targetHeight)
        {
            var outPath = Path.Combine(
                Path.GetDirectoryName(inputPath) ?? "",
                Path.GetFileNameWithoutExtension(inputPath) + $"_crop_{cropX}_{cropY}_{cropWidth}x{cropHeight}_to_{targetWidth}x{targetHeight}" + Path.GetExtension(inputPath));
            File.Copy(inputPath, outPath, true);
            return Task.FromResult(outPath);
        }

        public Task<string> ConcatAsync(string[] inputPaths)
        {
            // stub: pick first path and return as 'concatenated'
            if (inputPaths == null || inputPaths.Length == 0) throw new ArgumentException("No inputs");
            var outPath = Path.Combine(Path.GetDirectoryName(inputPaths[0]) ?? "", Path.GetFileNameWithoutExtension(inputPaths[0]) + "_concat" + Path.GetExtension(inputPaths[0]));
            File.Copy(inputPaths[0], outPath, true);
            return Task.FromResult(outPath);
        }
    }
}
