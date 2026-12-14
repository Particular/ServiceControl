namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationCategoryRetried : IDomainEvent
    {
        public DateTime RetriedAt { get; set; }
        public string CategoryId { get; set; }
    }
}
