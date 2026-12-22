using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OPOP.Core.Interfaces;
using OPOP.Core.Models;

namespace OPOP.Core.Services
{
    /// <summary>
    /// Very small in-memory scheduler stub. It does not implement real calendar rules;
    /// it provides Start/Stop and invokes a simple tick callback for demo purposes.
    /// </summary>
    public class StubScheduler : IScheduler
    {
        private Timer? _timer;
        private bool _running;

        public IList<ScheduleEntry> Entries { get; } = new List<ScheduleEntry>();

        public Task StartAsync()
        {
            if (_running) return Task.CompletedTask;
            _running = true;
            _timer = new Timer(Tick, null, 0, 1000);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            _timer?.Dispose();
            _timer = null;
            _running = false;
            return Task.CompletedTask;
        }

        private void Tick(object? state)
        {
            // demo: no-op. Real implementation would check Entries and trigger playout events
        }

        public void Dispose()
        {
            _timer?.Dispose();
        }
    }
}
