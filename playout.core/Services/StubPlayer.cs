using System;
using System.Threading.Tasks;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class StubPlayer : IPlayer
    {
        public bool IsPlaying { get; private set; }

        public Task PlayAsync(string sourceId)
        {
            IsPlaying = true;
            // simulate starting playback
            Console.WriteLine($"[StubPlayer] PlayAsync: {sourceId}");
            return Task.CompletedTask;
        }

        public Task CueAsync(string sourceId, double? startSeconds = null)
        {
            IsPlaying = false;
            Console.WriteLine($"[StubPlayer] CueAsync: {sourceId} start={startSeconds}");
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            IsPlaying = false;
            Console.WriteLine("[StubPlayer] StopAsync");
            return Task.CompletedTask;
        }

        public Task PauseAsync()
        {
            IsPlaying = false;
            Console.WriteLine("[StubPlayer] PauseAsync");
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            IsPlaying = false;
        }
    }
}
