using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServiceControl.Audit.Persistence.EFCore.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class IncludeSystemMessageInTimeSentIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_audit_messages_receiving_endpoint_name_time_sent",
                table: "audit_messages");

            migrationBuilder.DropIndex(
                name: "ix_audit_messages_time_sent",
                table: "audit_messages");

            migrationBuilder.CreateIndex(
                name: "ix_audit_messages_receiving_endpoint_name_time_sent",
                table: "audit_messages",
                columns: new[] { "receiving_endpoint_name", "time_sent" })
                .Annotation("Npgsql:IndexInclude", new[] { "is_system_message", "processed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_messages_time_sent",
                table: "audit_messages",
                column: "time_sent")
                .Annotation("Npgsql:IndexInclude", new[] { "is_system_message" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_audit_messages_receiving_endpoint_name_time_sent",
                table: "audit_messages");

            migrationBuilder.DropIndex(
                name: "ix_audit_messages_time_sent",
                table: "audit_messages");

            migrationBuilder.CreateIndex(
                name: "ix_audit_messages_receiving_endpoint_name_time_sent",
                table: "audit_messages",
                columns: new[] { "receiving_endpoint_name", "time_sent" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_messages_time_sent",
                table: "audit_messages",
                column: "time_sent");
        }
    }
}
