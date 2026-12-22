using System;
using System.IO;
using System.Threading.Tasks;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class StubAudioProcessor : IAudioProcessor
    {
        public Task<string> NormalizeAsync(string inputPath, string outputPath, float targetLevelDb = -20.0f)
        {
            // stub: copy input to output and pretend normalized
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? "");
            File.Copy(inputPath, outputPath, true);
            return Task.FromResult(outputPath);
        }

        public Task<string> AutoLevelAsync(string inputPath, string outputPath)
        {
            // stub: copy input to output and pretend leveled
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? "");
            File.Copy(inputPath, outputPath, true);
            return Task.FromResult(outputPath);
        }
    }
}
