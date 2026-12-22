using System;

namespace OPOP.Core.Models
{
    public class ScheduleEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string PlaylistName { get; set; } = string.Empty;
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public bool IsRecurring { get; set; }
        // Example recurrence: days of week mask, or CRON expression in extended implementation
        public string? RecurrenceRule { get; set; }
    }
}
