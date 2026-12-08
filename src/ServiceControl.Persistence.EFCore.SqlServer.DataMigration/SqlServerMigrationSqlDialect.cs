namespace ServiceControl.Persistence.EFCore.SqlServer.DataMigration;

using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using ServiceControl.Persistence.EFCore.DbContexts;
using ServiceControl.Persistence.EFCore.Entities;
using ServiceControl.Persistence.EFCore.Infrastructure;

/// <summary>
/// The migration's SQL Server statements. Two keys that differ only in case, accents, kana type, width or trailing spaces can be one row here, because a
/// column's collation decides what counts as equal, so the statements compare keys under the collation the
/// schema gives them and the batch is de-duplicated the same way before it is offered to the table.
/// </summary>
class SqlServerMigrationSqlDialect : SqlServerDialect, IMigrationSqlDialect
{
    OpenedKeys? OpenedState { get; set; }

    public async Task Open(ServiceControlDbContext dbContext, CancellationToken cancellationToken = default)
    {
        var sql = dbContext.GetService<ISqlGenerationHelper>();
        var collations = new Dictionary<(string Table, string Column), string>();
        var comparers = new Dictionary<(Type EntityType, string Property), IEqualityComparer<string>>();

        foreach (var entityType in dbContext.Model.GetEntityTypes())
        {
            if (entityType.GetTableName() is not { } tableName || entityType.FindPrimaryKey() is not { } key)
            {
                continue;
            }

            var storeObject = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
            var table = sql.DelimitIdentifier(tableName, entityType.GetSchema());

            foreach (var property in key.Properties.Where(property => property.ClrType == typeof(string)))
            {
                // A key property with no column of its own is refused by name when MigrationInsert builds the statement.
                if (property.GetColumnName(storeObject) is not { } column)
                {
                    continue;
                }

                var collation = await dbContext.Database
                    .SqlQuery<KeyColumnCollation>($"""
                        SELECT c.collation_name AS [Name],
                               CONVERT(int, COLLATIONPROPERTY(c.collation_name, 'ComparisonStyle')) AS [ComparisonStyle]
                        FROM sys.columns AS c
                        WHERE c.object_id = OBJECT_ID({table}) AND c.name = {column} AND c.collation_name IS NOT NULL
                        """)
                    .SingleOrDefaultAsync(cancellationToken)
                    ?? throw new InvalidOperationException($"The migration target found no collation for {tableName}.{column}, so the SQL Server schema is missing or not current. Run ServiceControl with --setup against this database first.");

                collations[(table, sql.DelimitIdentifier(column))] = collation.Name;
                comparers[(entityType.ClrType, property.Name)] = new PaddedKeyComparer(ComparerFor(collation.ComparisonStyle));
            }
        }

        OpenedState = new OpenedKeys(collations, comparers);
    }

    public IEqualityComparer<string> KeyComparer(Type entityType, string propertyName) =>
        Keys.Comparers.TryGetValue((entityType, propertyName), out var comparer)
            ? comparer
            : throw new ArgumentException($"{entityType.Name}.{propertyName} is not a string primary-key column, so it has no collation to compare under.");

    public int RowsPerStatement(int parametersPerRow) => MaxRowsPerStatement(parametersPerRow);

    // An nvarchar(n) column counts byte-pairs, which are UTF-16 units, so a surrogate pair takes two.
    public int TextLength(string value) => value.Length;

    // An nvarchar column stores any UTF-16 unit, U+0000 included.
    public char? RejectedCharacterIn(string value) => null;

    public async Task<IReadOnlyList<TEntity>> InsertMissing<TEntity>(ServiceControlDbContext dbContext, IReadOnlyList<TEntity> rows, CancellationToken cancellationToken = default) where TEntity : class
    {
        var insert = MigrationInsert<TEntity>.For(dbContext);
        var columns = string.Join(", ", insert.Columns);
        // The collation is an identifier sys.columns returned, and COLLATE takes no parameter.
        var partitionBy = string.Join(", ", insert.KeyColumns.Select(column =>
            Keys.Collations.TryGetValue((insert.Table, column), out var collation) ? $"{column} COLLATE {collation}" : column));
        var inserted = new List<TEntity>(rows.Count);

        foreach (var chunk in rows.Chunk(RowsPerStatement(insert.Columns.Count)))
        {
            // HOLDLOCK, or two writers can both find a key missing and both insert it.
            // FORCESEEK, because on a small table SQL Server scans a whole index instead of seeking the primary key, and HOLDLOCK then locks every row the scan reads.
            inserted.AddRange(await insert.Execute(
                dbContext,
                $"""
                 MERGE {insert.Table} WITH (HOLDLOCK, FORCESEEK) AS t
                 USING (
                     SELECT {columns}
                     FROM (
                         SELECT {columns}, ROW_NUMBER() OVER (PARTITION BY {partitionBy} ORDER BY [MigrationOrdinal]) AS [MigrationDuplicate]
                         FROM (VALUES
                 {ParameterRowsWithOrdinal(chunk.Length, insert.Columns.Count)}
                         ) AS v ({columns}, [MigrationOrdinal])
                     ) AS deduplicated
                     WHERE [MigrationDuplicate] = 1
                 ) AS s ({columns})
                 ON {string.Join(" AND ", insert.KeyColumns.Select(column => $"t.{column} = s.{column}"))}
                 WHEN NOT MATCHED THEN INSERT ({columns}) VALUES ({string.Join(", ", insert.Columns.Select(column => $"s.{column}"))})
                 OUTPUT {string.Join(", ", insert.KeyColumns.Select(column => $"inserted.{column}"))};
                 """,
                chunk,
                DeclareUnboundedTextAsMax,
                cancellationToken));
        }

        return inserted;
    }

    public async Task<int> AddLicensingEndpointThroughput(ServiceControlDbContext dbContext, IReadOnlyList<LicensingEndpointThroughputEntity> rows, CancellationToken cancellationToken = default)
    {
        var insert = MigrationInsert<LicensingEndpointThroughputEntity>.For(dbContext);
        var columns = string.Join(", ", insert.Columns);
        var counts = insert.Columns.Except(insert.KeyColumns).ToList();
        var collatedKeys = insert.KeyColumns.ToDictionary(column => column, column =>
            Keys.Collations.TryGetValue((insert.Table, column), out var collation) ? $"{column} COLLATE {collation}" : column);
        var written = 0;

        foreach (var chunk in rows.Chunk(RowsPerStatement(insert.Columns.Count)))
        {
            // HOLDLOCK, or two writers can both find a day missing and both insert it.
            // The output names the source's key values, because a stored name can differ from the chunk's by a trailing space and would match no row of it.
            written += (await insert.Execute(
                dbContext,
                $"""
                 MERGE {insert.Table} WITH (HOLDLOCK) AS t
                 USING (
                     SELECT {string.Join(", ", insert.Columns.Select(column => collatedKeys.TryGetValue(column, out var key) ? key : $"SUM({column})"))}
                     FROM (VALUES
                 {ParameterRows(chunk.Length, insert.Columns.Count)}
                     ) AS v ({columns})
                     GROUP BY {string.Join(", ", collatedKeys.Values)}
                 ) AS s ({columns})
                 ON {string.Join(" AND ", insert.KeyColumns.Select(column => $"t.{column} = s.{column}"))}
                 WHEN MATCHED THEN UPDATE SET {string.Join(", ", counts.Select(column => $"{column} = t.{column} + s.{column}"))}
                 WHEN NOT MATCHED THEN INSERT ({columns}) VALUES ({string.Join(", ", insert.Columns.Select(column => $"s.{column}"))})
                 OUTPUT {string.Join(", ", insert.KeyColumns.Select(column => $"s.{column}"))};
                 """,
                chunk,
                configureParameter: null,
                cancellationToken)).Count;
        }

        return written;
    }

    // EF declares unbounded text as nvarchar(4000) or nvarchar(max) by each value's length, and each new mix compiles its own plan.
    // Size -1 declares every such value as the nvarchar(max) its column already is.
    static void DeclareUnboundedTextAsMax(IProperty property, DbParameter parameter)
    {
        if (property.ClrType == typeof(string) && property.GetMaxLength() is null)
        {
            parameter.Size = -1;
        }
    }

    // COLLATIONPROPERTY's ComparisonStyle is 0 for a binary collation and for one that ignores nothing, and otherwise sets one bit for each thing the collation ignores.
    static StringComparer ComparerFor(int comparisonStyle)
    {
        if (comparisonStyle == 0)
        {
            return StringComparer.Ordinal;
        }

        var options = ComparisonStyleOptions
            .Where(style => (comparisonStyle & style.Bit) != 0)
            .Aggregate(CompareOptions.None, (combined, style) => combined | style.Option);

        return CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(options);
    }

    static readonly (int Bit, CompareOptions Option)[] ComparisonStyleOptions =
    [
        (1, CompareOptions.IgnoreCase),
        (2, CompareOptions.IgnoreNonSpace),
        (0x10000, CompareOptions.IgnoreKanaType),
        (0x20000, CompareOptions.IgnoreWidth)
    ];

    OpenedKeys Keys => OpenedState ?? throw new InvalidOperationException($"The SQL Server migration dialect is not open. Call {nameof(Open)} first.");

    sealed record OpenedKeys(
        IReadOnlyDictionary<(string Table, string Column), string> Collations,
        IReadOnlyDictionary<(Type EntityType, string Property), IEqualityComparer<string>> Comparers);

    sealed record KeyColumnCollation(string Name, int ComparisonStyle);

    // SQL Server pads the shorter value with spaces before it compares, so keys that differ only in trailing spaces are equal.
    sealed class PaddedKeyComparer(StringComparer inner) : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => inner.Equals(x?.TrimEnd(' '), y?.TrimEnd(' '));

        public int GetHashCode(string obj) => inner.GetHashCode(obj.TrimEnd(' '));
    }
}
