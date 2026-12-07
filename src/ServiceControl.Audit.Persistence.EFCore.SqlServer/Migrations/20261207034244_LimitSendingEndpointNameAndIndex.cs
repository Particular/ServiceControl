using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServiceControl.Audit.Persistence.EFCore.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class LimitSendingEndpointNameAndIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "SendingEndpointName",
                table: "AuditMessages",
                type: "nvarchar(450)",
                maxLength: 450,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AuditMessages_SendingEndpointName_CreatedOn",
                table: "AuditMessages",
                columns: new[] { "SendingEndpointName", "CreatedOn" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditMessages_SendingEndpointName_CreatedOn",
                table: "AuditMessages");

            migrationBuilder.AlterColumn<string>(
                name: "SendingEndpointName",
                table: "AuditMessages",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(450)",
                oldMaxLength: 450,
                oldNullable: true);
        }
    }
}
