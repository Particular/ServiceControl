using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServiceControl.Audit.Persistence.EFCore.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class IncludeSystemMessageInTimeSentIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditMessages_ReceivingEndpointName_TimeSent",
                table: "AuditMessages");

            migrationBuilder.DropIndex(
                name: "IX_AuditMessages_TimeSent",
                table: "AuditMessages");

            migrationBuilder.CreateIndex(
                name: "IX_AuditMessages_ReceivingEndpointName_TimeSent",
                table: "AuditMessages",
                columns: new[] { "ReceivingEndpointName", "TimeSent" })
                .Annotation("SqlServer:Include", new[] { "IsSystemMessage", "ProcessedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditMessages_TimeSent",
                table: "AuditMessages",
                column: "TimeSent")
                .Annotation("SqlServer:Include", new[] { "IsSystemMessage" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditMessages_ReceivingEndpointName_TimeSent",
                table: "AuditMessages");

            migrationBuilder.DropIndex(
                name: "IX_AuditMessages_TimeSent",
                table: "AuditMessages");

            migrationBuilder.CreateIndex(
                name: "IX_AuditMessages_ReceivingEndpointName_TimeSent",
                table: "AuditMessages",
                columns: new[] { "ReceivingEndpointName", "TimeSent" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditMessages_TimeSent",
                table: "AuditMessages",
                column: "TimeSent");
        }
    }
}
