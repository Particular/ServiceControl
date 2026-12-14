namespace ServiceControl.Migration
{
    using System;
    using Infrastructure.DomainEvents;

    public class MigrationAcknowledged : IDomainEvent
    {
        public DateTime AcknowledgedAt { get; set; }
    }
}
