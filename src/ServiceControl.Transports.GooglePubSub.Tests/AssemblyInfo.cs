using NUnit.Framework;

// Each fixture creates its Pub/Sub resources under its own prefix segment; see TransportTestsConfiguration
[assembly: Parallelizable(ParallelScope.Fixtures)]