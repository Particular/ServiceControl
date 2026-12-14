namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationCategoryPaused : IDomainEvent
    {
        public DateTime PausedAt { get; set; }
        public string CategoryId { get; set; }
    }
}
