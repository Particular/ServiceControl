namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationCancelled : IDomainEvent
    {
        public DateTime CancelledAt { get; set; }
        public string[] AbandonedCategoryIds { get; set; }
        public long CopiedCount { get; set; }
        public long SkippedCount { get; set; }
    }
}
