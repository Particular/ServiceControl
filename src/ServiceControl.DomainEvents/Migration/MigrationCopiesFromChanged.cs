namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationCopiesFromChanged : IDomainEvent
    {
        public DateTime ChangedAt { get; set; }
        public string CategoryId { get; set; }
        public DateTime? PreviousCopiesFrom { get; set; }
        public DateTime? CopiesFrom { get; set; }
        public bool Reopened { get; set; }
        public bool WaitsForRetry { get; set; }
    }
}
