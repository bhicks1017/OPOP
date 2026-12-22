using System;

namespace OPOP.NDI
{
    internal static class NdiRuntimeContext
    {
        private static readonly object Sync = new object();
        private static int _refCount;

        public static bool TryAcquire(out string? error)
        {
            error = null;

            lock (Sync)
            {
                if (_refCount == 0)
                {
                    try
                    {
                        if (!NdiRuntimeLoader.TryEnsureLoaded(out error))
                            return false;

                        if (!NativeMethods.NDIlib_initialize())
                        {
                            error = "NDI initialization failed (NDIlib_initialize returned false). Ensure NDI Runtime is installed and Processing.NDI.Lib.x64.dll is accessible.";
                            return false;
                        }
                    }
                    catch (DllNotFoundException dnfe)
                    {
                        error = $"NDI runtime DLL not found: {dnfe.Message}. Confirm Processing.NDI.Lib.x64.dll is installed in the system PATH or application folder.";
                        return false;
                    }
                    catch (Exception ex)
                    {
                        error = $"NDI runtime initialization error: {ex.GetType().Name}: {ex.Message}";
                        return false;
                    }
                }

                _refCount++;
                return true;
            }
        }

        public static void Release()
        {
            lock (Sync)
            {
                if (_refCount <= 0)
                {
                    _refCount = 0;
                    return;
                }

                _refCount--;
                if (_refCount == 0)
                {
                    try { NativeMethods.NDIlib_destroy(); } catch { }
                }
            }
        }

        private static class NativeMethods
        {
            [System.Runtime.InteropServices.DllImport("Processing.NDI.Lib.x64.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl, EntryPoint = "NDIlib_initialize")]
            [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.I1)]
            public static extern bool NDIlib_initialize();

            [System.Runtime.InteropServices.DllImport("Processing.NDI.Lib.x64.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl, EntryPoint = "NDIlib_destroy")]
            public static extern void NDIlib_destroy();
        }
    }
}
