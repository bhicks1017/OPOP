using System;

namespace OPOP.NDI
{
    public static class NdiPrerequisites
    {
        public static bool TryValidateRuntime(out string? error)
        {
            error = null;

            if (!NdiRuntimeLoader.TryEnsureLoaded(out error))
                return false;

            if (!NdiRuntimeContext.TryAcquire(out error))
                return false;

            try
            {
                return true;
            }
            finally
            {
                NdiRuntimeContext.Release();
            }
        }
    }
}
