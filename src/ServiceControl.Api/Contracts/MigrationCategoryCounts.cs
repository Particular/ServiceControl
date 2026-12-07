namespace ServiceControl.Api.Contracts;

/// <summary>How many categories of one kind are in each operator state.</summary>
public class MigrationCategoryCounts
{
    public int Total { get; set; }

    public int Done { get; set; }

    public int Abandoned { get; set; }

    public int Failed { get; set; }

    public int Copying { get; set; }
}
