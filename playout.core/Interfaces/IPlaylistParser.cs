using System.Threading.Tasks;

namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Parse external playlist formats (XML, MagicSoft, etc.) into the canonical Playlist model.
    /// </summary>
    public interface IPlaylistParser
    {
        Task<Models.Playlist> ParseAsync(string filePath);
    }
}
