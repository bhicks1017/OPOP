using System;
using System.Collections.Generic;

namespace OPOP.Core.Models
{
    public class ClipGroup
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;

        /// <summary>
        /// Optional parent group id. Null means this is a top-level group.
        /// </summary>
        public string? ParentGroupId { get; set; }

        /// <summary>
        /// Ordered child group ids for nested grouping.
        /// </summary>
        public List<string> ChildGroupIds { get; set; } = new List<string>();

        /// <summary>
        /// Ordered list of item ids in the group.
        /// </summary>
        public List<string> ItemIds { get; set; } = new List<string>();

        /// <summary>
        /// UI expand/collapse state for tree-style views.
        /// </summary>
        public bool IsExpanded { get; set; } = true;

        /// <summary>
        /// If true, group is stacked (play simultaneously) instead of sequential
        /// </summary>
        public bool IsStacked { get; set; }

        /// <summary>
        /// Whether this group is enabled (can be scheduled/played)
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Days of week mask when this group should be active (optional)
        /// </summary>
        public DayOfWeekFlags DaysOfWeek { get; set; }

        /// <summary>
        /// Preferred time of day to play this group (optional)
        /// </summary>
        public TimeSpan? PlayTime { get; set; }
    }
}
