using System;
using System.IO;
using System.Runtime.InteropServices;

namespace OPOP.NDI
{
    internal static class NdiRuntimeLoader
    {
        private const string DllName = "Processing.NDI.Lib.x64.dll";
        private static readonly object Sync = new object();
        private static IntPtr _handle;

        static NdiRuntimeLoader()
        {
            NativeLibrary.SetDllImportResolver(typeof(NdiRuntimeLoader).Assembly, (name, assembly, searchPath) =>
            {
                if (!string.Equals(name, DllName, StringComparison.OrdinalIgnoreCase))
                    return IntPtr.Zero;

                if (!TryEnsureLoaded(out var error))
                    throw new DllNotFoundException(error);

                return _handle;
            });
        }

        public static bool TryEnsureLoaded(out string? error)
        {
            lock (Sync)
            {
                return TryEnsureLoadedUnsafe(out error);
            }
        }

        private static bool TryEnsureLoadedUnsafe(out string? error)
        {
            error = null;

            if (_handle != IntPtr.Zero)
                return true;

            foreach (var dir in GetBundledSearchDirs())
            {
                if (TryLoadFromDirectory(dir))
                    return true;
            }

            try
            {
                if (NativeLibrary.TryLoad(DllName, out _handle))
                    return true;
            }
            catch { }

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var searchRoots = new[]
            {
                Path.Combine(programFiles, "NDI"),
                Path.Combine(programFilesX86, "NDI"),
                Path.Combine(programFiles, "NewTek"),
                Path.Combine(programFilesX86, "NewTek"),
                Path.Combine(programFiles, "NDI Tools"),
                Path.Combine(programFilesX86, "NDI Tools")
            };

            foreach (var root in searchRoots)
            {
                if (!Directory.Exists(root))
                    continue;

                string[] matches;
                try
                {
                    matches = Directory.GetFiles(root, DllName, SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var dllPath in matches)
                {
                    try
                    {
                        if (NativeLibrary.TryLoad(dllPath, out _handle))
                            return true;
                    }
                    catch { }
                }
            }

            error = $"NDI runtime '{DllName}' not found in PATH or common install locations.";
            return false;
        }

        private static IEnumerable<string> GetBundledSearchDirs()
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void add(string? path)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    dirs.Add(path);
            }

            add(AppContext.BaseDirectory);
            add(Path.GetDirectoryName(Environment.ProcessPath));
            add(AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string nativeDirs
                ? nativeDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(dir => File.Exists(Path.Combine(dir, DllName)))
                : null);
            add(Path.Combine(AppContext.BaseDirectory ?? string.Empty, "ndi"));
            add(Path.Combine(AppContext.BaseDirectory ?? string.Empty, "NDI"));
            var runtimeDir = Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR");
            if (!string.IsNullOrWhiteSpace(runtimeDir))
            {
                add(runtimeDir);
                add(Path.Combine(runtimeDir, "Bin"));
                add(Path.Combine(runtimeDir, "Bin", "x64"));
                add(Path.Combine(runtimeDir, "v6"));
            }
            return dirs;
        }

        private static bool TryLoadFromDirectory(string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    return false;

                var direct = Path.Combine(dir, DllName);
                return File.Exists(direct) && NativeLibrary.TryLoad(direct, out _handle);
            }
            catch { }

            return false;
        }

    }
}
