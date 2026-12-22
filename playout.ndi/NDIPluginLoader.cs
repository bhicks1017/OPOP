using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using OPOP.Core.Interfaces;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("OPOP.Server")]

namespace OPOP.NDI
{
    /// <summary>
    /// Attempts to load an optional 'real' NDI implementation from a plugin assembly at runtime.
    /// If no plugin is found or loading fails, falls back to the built-in stub NDISender.
    ///
    /// Plugin contract (optional): an assembly named OPOP.NDI.Real.dll that contains a type
    /// implementing OPOP.Core.Interfaces.IOutput (for example OPOP.NDI.Real.NDISender).
    /// The loader will try to find any concrete type that implements IOutput and has a constructor
    /// that accepts an optional string (name) or a parameterless constructor.
    ///
    /// This keeps the main codebase free of native NDI SDK dependencies; the real implementation
    /// can be delivered as a separate optional package that references the NDI native libs.
    /// </summary>
    public static class NDIPluginLoader
    {
        private static readonly string[] CandidateNames = new[] { "OPOP.NDI.Real.dll", "NDIPlugin.dll", "OPOP.NDI.Plugin.dll" };

        /// <summary>
        /// Discovers NDI source names through an optional real NDI plugin if available.
        /// </summary>
        public static IReadOnlyList<string> DiscoverSourceNames()
        {
            try
            {
                var directSources = NDISourceDiscovery.DiscoverSourceNames();
                if (directSources.Count > 0)
                {
                    return directSources;
                }
            }
            catch
            {
                // ignore and continue to plugin fallback
            }

            try
            {
                var baseDir = AppContext.BaseDirectory ?? Directory.GetCurrentDirectory();

                foreach (var candidate in CandidateNames)
                {
                    var path = Path.Combine(baseDir, candidate);
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    try
                    {
                        var asm = Assembly.LoadFrom(path);
                        var discovered = TryDiscoverSourceNamesFromAssembly(asm);
                        if (discovered.Count > 0)
                        {
                            return discovered;
                        }
                    }
                    catch
                    {
                        // ignore and try next candidate
                    }
                }
            }
            catch
            {
                // ignore and return empty set
            }

            return Array.Empty<string>();
        }

        private static IReadOnlyList<string> TryDiscoverSourceNamesFromAssembly(Assembly asm)
        {
            var methods = asm
                .GetTypes()
                .Where(t => t.IsClass && !t.IsAbstract)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(m => m.GetParameters().Length == 0)
                .Where(m => string.Equals(m.Name, "DiscoverSourceNames", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(m.Name, "GetSourceNames", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(m.Name, "DiscoverSources", StringComparison.OrdinalIgnoreCase));

            foreach (var method in methods)
            {
                try
                {
                    var result = method.Invoke(null, null);
                    if (result is IEnumerable<string> names)
                    {
                        return names
                            .Where(n => !string.IsNullOrWhiteSpace(n))
                            .Select(n => n.Trim())
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                    }
                }
                catch
                {
                    // ignore this method and keep searching
                }
            }

            return Array.Empty<string>();
        }

        /// <summary>
        /// Create an IOutput instance. Returns a real implementation if a plugin can be loaded, otherwise returns the stub NDISender.
        /// </summary>
        public static IOutput CreateSender(string name = "NDI Output")
        {
            try
            {
                var baseDir = AppContext.BaseDirectory ?? Directory.GetCurrentDirectory();

                foreach (var candidate in CandidateNames)
                {
                    var path = Path.Combine(baseDir, candidate);
                    if (!File.Exists(path)) continue;

                    try
                    {
                        var asm = Assembly.LoadFrom(path);
                        var outputTypes = asm.GetTypes().Where(t => typeof(IOutput).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass).ToArray();
                        if (outputTypes.Length == 0) continue;

                        // Prefer a type named NDISender if present
                        var type = outputTypes.FirstOrDefault(t => string.Equals(t.Name, "NDISender", StringComparison.OrdinalIgnoreCase)) ?? outputTypes[0];

                        // Find a constructor that accepts (string) or parameterless
                        var ctor = type.GetConstructor(new[] { typeof(string) }) ?? type.GetConstructor(Type.EmptyTypes);
                        if (ctor == null) continue;

                        object instance = ctor.GetParameters().Length == 1 ? ctor.Invoke(new object[] { name }) : ctor.Invoke(null);
                        if (instance is IOutput output)
                        {
                            return output;
                        }
                    }
                    catch
                    {
                        // ignore and try next candidate
                    }
                }
            }
            catch
            {
                // ignore and fall back to stub
            }

            // Fallback to built-in stub
            return new NDISender("OPOP - " + name);
        }
    }
}
