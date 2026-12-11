using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class AddControlCommands : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ControlCommands",
                table: "EndpointInstances",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "ControlCommands",
                table: "ActiveTimeouts",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ControlCommands",
                table: "EndpointInstances");

            migrationBuilder.DropColumn(
                name: "ControlCommands",
                table: "ActiveTimeouts");
        }
    }
}
