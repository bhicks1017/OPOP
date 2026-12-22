using System.Collections.Generic;
using System.Linq;
using OPOP.Core.Models;
using OPOP.Core.Services;

namespace OPOP.Core.Parsing
{
    public static class MagicSoftLiveMapper
    {
        /// <summary>
        /// Convert MagicSoft LiveEvent1–4 into OPOP LiveInput objects.
        /// </summary>
        public static void RemapLiveInputs(Playlist playlist, LiveInputManager inputMgr)
        {
            foreach (var item in playlist.Items.Where(x => x.IsLive))
            {
                if (string.IsNullOrEmpty(item.LiveSourceId))
                    continue;

                // MagicSoft uses: 1, 2, 3, 4
                string magicId = item.LiveSourceId;

                // Do we already have a matching live input?
                var existing = inputMgr.Inputs.FirstOrDefault(x => x.Id == magicId);
                if (existing != null)
                {
                    item.LiveSourceId = existing.Id;
                    continue;
                }

                // Create new OPOP LiveInput from MagicSoft entry
                var newInput = new LiveInput
                {
                    Id = magicId,
                    Name = $"MagicSoft LiveEvent {magicId}",
                    SourceType = LiveSourceType.NDI,
                    SourceLocation = $"NDI_LiveSource_{magicId}"
                };

                inputMgr.Add(newInput);

                // Remap item to this new LiveInput
                item.LiveSourceId = newInput.Id;
            }
        }
    }
}