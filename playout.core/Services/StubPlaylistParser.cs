using System.IO;
using System.Threading.Tasks;
using OPOP.Core.Interfaces;
using OPOP.Core.Models;

namespace OPOP.Core.Services
{
    public class StubPlaylistParser : IPlaylistParser
    {
        public Task<Playlist> ParseAsync(string filePath)
        {
            var p = new Playlist { Name = Path.GetFileNameWithoutExtension(filePath) };
            // simple stub: add the file as a single item
            p.Items.Add(new PlaylistItem { Id = filePath, Title = p.Name, DurationSeconds = null, IsLive = false });
            return Task.FromResult(p);
        }
    }
}
