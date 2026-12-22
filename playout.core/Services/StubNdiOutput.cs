using System;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class StubNdiOutput : INdiOutput
    {
        private bool _started;

        public void Start(string name)
        {
            _started = true;
            // No-op stub: in real implementation you would initialize NDI sender here
        }

        public void Stop()
        {
            _started = false;
        }

        public void SendFrame(ReadOnlySpan<byte> rgba, int width, int height, long timestampMs = 0)
        {
            if (!_started) return;
            // No-op stub: accept frame but do not send
        }

        public void Dispose()
        {
            _started = false;
        }
    }
}
