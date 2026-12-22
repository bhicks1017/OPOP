using System;
using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Scheduler schedules playlists and invokes playout actions at the right times.
    /// </summary>
    public interface IScheduler : IDisposable
    {
        /// <summary>
        /// Load schedule configuration and start scheduling loop.
        /// </summary>
        Task StartAsync();

        /// <summary>
        /// Stop the scheduler loop.
        /// </summary>
        Task StopAsync();
    }
}
