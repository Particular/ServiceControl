using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServiceControl.Audit.Persistence.EFCore.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddBodySearchText : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(FullTextSearchSql.DropIndex, suppressTransaction: true);
            migrationBuilder.Sql(FullTextSearchSql.AddBodySearchText, suppressTransaction: true);
            migrationBuilder.Sql(FullTextSearchSql.CreateIndexOnBodySearchText, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(FullTextSearchSql.DropIndex, suppressTransaction: true);
            migrationBuilder.Sql(FullTextSearchSql.DropBodySearchText, suppressTransaction: true);
            migrationBuilder.Sql(FullTextSearchSql.CreateIndex, suppressTransaction: true);
        }
    }
}
