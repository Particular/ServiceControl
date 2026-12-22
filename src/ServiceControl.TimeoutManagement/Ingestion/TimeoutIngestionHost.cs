namespace ServiceControl.TimeoutManagement.Ingestion;

/// <summary>Which kind of host runs the receiver. A dedicated host exists for the component, so it stops when the receiver cannot start.</summary>
sealed record TimeoutIngestionHost(bool IsDedicated);
