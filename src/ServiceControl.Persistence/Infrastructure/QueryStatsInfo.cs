namespace ServiceControl.Persistence.Infrastructure
{
    using ServiceControl.Infrastructure;

    public readonly struct QueryStatsInfo
    {
        public readonly DataVersion Version;
        public readonly long TotalCount;

        public QueryStatsInfo(DataVersion version, long totalCount)
        {
            Version = version;
            TotalCount = totalCount;
        }

        public static readonly QueryStatsInfo Zero = new(DataVersion.None, 0);
    }
}