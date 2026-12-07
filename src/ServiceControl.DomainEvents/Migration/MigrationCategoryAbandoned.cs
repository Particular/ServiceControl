namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationCategoryAbandoned : IDomainEvent
    {
        public DateTime AbandonedAt { get; set; }
        public string CategoryId { get; set; }
        public string[] AbandonedCategoryIds { get; set; }
        public long CopiedCount { get; set; }
        public long SkippedCount { get; set; }
    }
}
