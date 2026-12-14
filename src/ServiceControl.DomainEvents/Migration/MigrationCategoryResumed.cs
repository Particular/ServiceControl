namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationCategoryResumed : IDomainEvent
    {
        public DateTime ResumedAt { get; set; }
        public string CategoryId { get; set; }
    }
}
