using System;
using System.Threading;
using System.Threading.Tasks;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class StubStreamSource : IStreamSource
    {
        private bool _running;
        public string Id { get; }
        public string? Name { get; }

        public StubStreamSource(string id, string? name = null)
        {
            Id = id;
            Name = name ?? id;
        }

        public bool IsRunning => _running;

        public Task StartAsync()
        {
            _running = true;
            // simulate async startup
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            _running = false;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _running = false;
        }
    }
}
