using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace OPOP.NDI
{
    internal static class NDISourceDiscovery
    {
        private const string NdiRuntimeDll = "Processing.NDI.Lib.x64.dll";

        public static IReadOnlyList<string> DiscoverSourceNames(int waitTimeoutMs = 1500, int maxWaitCycles = 4)
        {
            return TryDiscoverSourceNames(out var names, out _, waitTimeoutMs, maxWaitCycles) ? names : Array.Empty<string>();
        }

        public static bool TryDiscoverSourceNames(out IReadOnlyList<string> names, out string? diagnostic, int waitTimeoutMs = 2000, int maxWaitCycles = 10)
        {
            var discoveredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            names = Array.Empty<string>();
            diagnostic = null;
            var runtimeAcquired = false;

            try
            {
                if (!TryEnsureRuntimeLoaded(out var runtimeDiagnostic))
                {
                    diagnostic = runtimeDiagnostic;
                    return false;
                }

                if (!NdiRuntimeContext.TryAcquire(out diagnostic))
                {
                    return false;
                }
                runtimeAcquired = true;

                var extraIpsText = BuildExtraIpsHint();
                var extraIpsPtr = string.IsNullOrWhiteSpace(extraIpsText)
                    ? IntPtr.Zero
                    : Marshal.StringToHGlobalAnsi(extraIpsText);

                var findCreate = new NativeMethods.NDIlib_find_create_t
                {
                    show_local_sources = true,
                    p_groups = IntPtr.Zero,
                    p_extra_ips = extraIpsPtr
                };

                var finder = NativeMethods.NDIlib_find_create_v2(ref findCreate);
                if (finder == IntPtr.Zero)
                {
                    if (extraIpsPtr != IntPtr.Zero)
                        Marshal.FreeHGlobal(extraIpsPtr);
                    diagnostic = "NDI finder creation failed (NDIlib_find_create_v2 returned null).";
                    return false;
                }

                var maxSourceCountSeen = 0;
                try
                {
                    for (var i = 0; i < maxWaitCycles; i++)
                    {
                        NativeMethods.NDIlib_find_wait_for_sources(finder, (uint)waitTimeoutMs);

                        var sourcesPtr = NativeMethods.NDIlib_find_get_current_sources(finder, out var sourceCount);
                        maxSourceCountSeen = Math.Max(maxSourceCountSeen, sourceCount);
                        if (sourcesPtr == IntPtr.Zero || sourceCount <= 0)
                        {
                            continue;
                        }

                        var sourceSize = Marshal.SizeOf<NativeMethods.NDIlib_source_t>();
                        for (var sourceIndex = 0; sourceIndex < sourceCount; sourceIndex++)
                        {
                            var entryPtr = IntPtr.Add(sourcesPtr, sourceIndex * sourceSize);
                            var source = Marshal.PtrToStructure<NativeMethods.NDIlib_source_t>(entryPtr);

                            var ndiName = ReadNativeString(source.p_ndi_name);
                            var urlAddress = ReadNativeString(source.p_url_address);
                            var candidate = !string.IsNullOrWhiteSpace(ndiName) ? ndiName : urlAddress;

                            if (!string.IsNullOrWhiteSpace(candidate))
                            {
                                discoveredNames.Add(candidate.Trim());
                            }
                        }
                    }
                }
                finally
                {
                    NativeMethods.NDIlib_find_destroy(finder);
                    if (extraIpsPtr != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(extraIpsPtr);
                    }
                }

                if (discoveredNames.Count == 0 && maxSourceCountSeen > 0)
                {
                    diagnostic = $"NDI discovery observed {maxSourceCountSeen} source entries, but names were empty. This usually indicates an interop/runtime mismatch.";
                }
            }
            catch (DllNotFoundException ex)
            {
                diagnostic = $"NDI runtime DLL not found: {ex.Message}";
                return false;
            }
            catch (EntryPointNotFoundException ex)
            {
                diagnostic = $"NDI runtime entry point mismatch: {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                diagnostic = $"NDI discovery error: {ex.Message}";
                return false;
            }
            finally
            {
                if (runtimeAcquired)
                    NdiRuntimeContext.Release();
            }

            names = discoveredNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Count == 0)
            {
                diagnostic ??= "NDI runtime loaded, but no sources were returned during discovery. Verify sender and receiver are on the same network/subnet and no firewall is blocking NDI discovery traffic.";
            }
            else
            {
                diagnostic = $"NDI discovery succeeded. Found {names.Count} source(s).";
            }

            return true;
        }

        private static string ReadNativeString(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero)
                return string.Empty;

            try
            {
                return Marshal.PtrToStringUTF8(ptr) ?? Marshal.PtrToStringAnsi(ptr) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static readonly string[] PreferredNdiSubnetHints = Enumerable.Range(1, 254)
            .Where(host => host != 82)
            .Select(host => $"10.27.1.{host}")
            .ToArray();

        private static string BuildExtraIpsHint()
        {
            var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "127.0.0.1" };
            AddPreferredSubnetHints(addresses);
            AddConfiguredExtraIps(addresses);

            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    IPInterfaceProperties ipProps;
                    try
                    {
                        ipProps = nic.GetIPProperties();
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var address in EnumerateDiscoveryAddresses(ipProps))
                    {
                        addresses.Add(address);
                    }
                }
            }
            catch
            {
            }

            return string.Join(",", addresses);
        }

        private static void AddPreferredSubnetHints(HashSet<string> addresses)
        {
            foreach (var hint in PreferredNdiSubnetHints)
            {
                if (IPAddress.TryParse(hint, out var address) && IsUsableDiscoveryAddress(address))
                {
                    addresses.Add(address.ToString());
                }
            }
        }

        private static void AddConfiguredExtraIps(HashSet<string> addresses)
        {
            var configured = Environment.GetEnvironmentVariable("OPOP_NDI_EXTRA_IPS");
            if (string.IsNullOrWhiteSpace(configured))
                return;

            foreach (var token in configured.Split(new[] { ',', ';', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (IPAddress.TryParse(token.Trim(), out var address) && IsUsableDiscoveryAddress(address))
                {
                    addresses.Add(address.ToString());
                }
            }
        }

        private static IEnumerable<string> EnumerateDiscoveryAddresses(IPInterfaceProperties ipProps)
        {
            foreach (var unicast in ipProps.UnicastAddresses)
            {
                if (IsUsableDiscoveryAddress(unicast.Address))
                {
                    yield return unicast.Address.ToString();
                }
            }

            foreach (var gateway in ipProps.GatewayAddresses)
            {
                if (IsUsableDiscoveryAddress(gateway.Address))
                {
                    yield return gateway.Address.ToString();
                }
            }

            foreach (var dns in ipProps.DnsAddresses)
            {
                if (IsUsableDiscoveryAddress(dns))
                {
                    yield return dns.ToString();
                }
            }
        }

        private static bool IsUsableDiscoveryAddress(IPAddress? address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                return false;

            return !address.Equals(IPAddress.Any) &&
                   !address.Equals(IPAddress.None) &&
                   !string.Equals(address.ToString(), "255.255.255.255", StringComparison.Ordinal);
        }

        private static bool TryEnsureRuntimeLoaded(out string diagnostic)
        {
            var loaded = NdiRuntimeLoader.TryEnsureLoaded(out var error);
            diagnostic = error ?? "NDI runtime loaded.";
            return loaded;
        }

        private static IEnumerable<string> BuildRuntimeCandidates()
        {
            var baseDir = AppContext.BaseDirectory ?? Directory.GetCurrentDirectory();
            yield return Path.Combine(baseDir, NdiRuntimeDll);

            var ndiRuntimeDir = Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR");
            if (!string.IsNullOrWhiteSpace(ndiRuntimeDir))
            {
                yield return Path.Combine(ndiRuntimeDir, NdiRuntimeDll);
                yield return Path.Combine(ndiRuntimeDir, "Bin", NdiRuntimeDll);
                yield return Path.Combine(ndiRuntimeDir, "Bin", "x64", NdiRuntimeDll);
                yield return Path.Combine(ndiRuntimeDir, "v6", NdiRuntimeDll);
            }

            foreach (var root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                     })
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;

                var ndi6RuntimeRoot = Path.Combine(root, "NDI", "NDI 6 Runtime");
                var ndi6ToolsRoot = Path.Combine(root, "NDI", "NDI 6 Tools");

                yield return Path.Combine(ndi6RuntimeRoot, NdiRuntimeDll);
                yield return Path.Combine(ndi6RuntimeRoot, "v6", NdiRuntimeDll);
                yield return Path.Combine(ndi6RuntimeRoot, "Bin", NdiRuntimeDll);
                yield return Path.Combine(ndi6RuntimeRoot, "Bin", "x64", NdiRuntimeDll);

                yield return Path.Combine(ndi6ToolsRoot, NdiRuntimeDll);
                yield return Path.Combine(ndi6ToolsRoot, "Bin", NdiRuntimeDll);
                yield return Path.Combine(ndi6ToolsRoot, "Bin", "x64", NdiRuntimeDll);

                yield return Path.Combine(root, "NDI", "NDI 5 Runtime", "v5", NdiRuntimeDll);
                yield return Path.Combine(root, "NDI", "NDI 5 Runtime", "v5", "Bin", NdiRuntimeDll);
                yield return Path.Combine(root, "NDI", "NDI 5 Runtime", "v5", "Bin", "x64", NdiRuntimeDll);

                yield return Path.Combine(root, "NewTek", "NDI 5 Runtime", "v5", NdiRuntimeDll);
                yield return Path.Combine(root, "NewTek", "NDI 4 Runtime", "v4", NdiRuntimeDll);

                foreach (var candidate in ProbeKnownNdiRoots(ndi6RuntimeRoot, ndi6ToolsRoot))
                {
                    yield return candidate;
                }
            }

            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var segment in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return Path.Combine(segment, NdiRuntimeDll);
            }
        }

        private static IEnumerable<string> ProbeKnownNdiRoots(params string[] roots)
        {
            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    continue;

                IEnumerable<string> matches;
                try
                {
                    matches = Directory.EnumerateFiles(root, NdiRuntimeDll, SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var match in matches)
                {
                    yield return match;
                }
            }
        }

        private static class NativeMethods
        {
            [DllImport("Processing.NDI.Lib.x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_find_create_v2")]
            public static extern IntPtr NDIlib_find_create_v2(ref NDIlib_find_create_t p_create_settings);

            [DllImport("Processing.NDI.Lib.x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_find_destroy")]
            public static extern void NDIlib_find_destroy(IntPtr p_instance);

            [DllImport("Processing.NDI.Lib.x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_find_wait_for_sources")]
            [return: MarshalAs(UnmanagedType.I1)]
            public static extern bool NDIlib_find_wait_for_sources(IntPtr p_instance, uint timeout_in_ms);

            [DllImport("Processing.NDI.Lib.x64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_find_get_current_sources")]
            public static extern IntPtr NDIlib_find_get_current_sources(IntPtr p_instance, out int p_no_sources);

            [StructLayout(LayoutKind.Sequential)]
            public struct NDIlib_find_create_t
            {
                [MarshalAs(UnmanagedType.I1)]
                public bool show_local_sources;
                public IntPtr p_groups;
                public IntPtr p_extra_ips;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct NDIlib_source_t
            {
                public IntPtr p_ndi_name;
                public IntPtr p_url_address;
            }
        }
    }
}
