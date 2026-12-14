namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationCategoryStarted : IDomainEvent
    {
        public DateTime StartedAt { get; set; }
        public string CategoryId { get; set; }
        public DateTime? CopiesFrom { get; set; }
    }
}
