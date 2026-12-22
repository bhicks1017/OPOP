using System;

namespace OPOP.Core.Models
{
    public class LiveInput
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;

        public LiveSourceType SourceType { get; set; }
        public string SourceLocation { get; set; } = string.Empty;
        public int SourceSlot { get; set; } = 1;
    }
}