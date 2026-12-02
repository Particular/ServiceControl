namespace ServiceControl.Audit.Persistence.EFCore.SqlServer;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

// BodySearchText is a computed column for the full text index only. The EF model leaves it out, so loading or inserting an audit message never computes it.
static class BodySearchText
{
    public const string ColumnName = "BodySearchText";

    // Never runs as C#: EF replaces the call with CONTAINS on BodySearchText in the table that the bodyText argument comes from.
    public static bool Contains(string? bodyText, string searchCondition) =>
        throw new InvalidOperationException($"{nameof(BodySearchText)}.{nameof(Contains)} only runs as SQL inside an EF Core query.");

    public static void Register(ModelBuilder modelBuilder) =>
        modelBuilder
            .HasDbFunction(typeof(BodySearchText).GetMethod(nameof(Contains))!)
            .HasTranslation(arguments =>
            {
                var bodyText = (ColumnExpression)arguments[0];
                var searchText = new ColumnExpression(ColumnName, bodyText.TableAlias, typeof(string), bodyText.TypeMapping, nullable: true);

                return new SqlFunctionExpression("CONTAINS", [searchText, arguments[1]], nullable: false, argumentsPropagateNullability: [false, false], typeof(bool), typeMapping: null);
            });
}
