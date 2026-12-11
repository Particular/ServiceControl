using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ActiveTimeouts",
                columns: table => new
                {
                    TimeoutId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    Rank = table.Column<byte>(type: "tinyint", nullable: false),
                    State = table.Column<byte>(type: "tinyint", nullable: false),
                    EndpointName = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    SagaType = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    SagaId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    TimeoutType = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    DueUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RequestedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastChangedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    TerminalUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ControlQueue = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    Routing = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    MessageId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    CorrelationValue = table.Column<string>(type: "nvarchar(1024)", maxLength: 1024, nullable: true),
                    PayloadContentType = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    Payload = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    DetailsVersion = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActiveTimeouts", x => x.TimeoutId);
                });

            migrationBuilder.CreateTable(
                name: "ComponentState",
                columns: table => new
                {
                    Key = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Value = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComponentState", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "EndpointInstances",
                columns: table => new
                {
                    EndpointName = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    HostId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ProtocolMajor = table.Column<int>(type: "int", nullable: false),
                    ProtocolMinor = table.Column<int>(type: "int", nullable: false),
                    LastSentUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastReceivedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EndpointInstances", x => new { x.EndpointName, x.HostId });
                });

            migrationBuilder.CreateTable(
                name: "Leases",
                columns: table => new
                {
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Owner = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Leases", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "Operations",
                columns: table => new
                {
                    OperationId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    TimeoutId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Kind = table.Column<byte>(type: "tinyint", nullable: false),
                    ExpectedVersion = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<byte>(type: "tinyint", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Operations", x => x.OperationId);
                });

            migrationBuilder.CreateTable(
                name: "Parked",
                columns: table => new
                {
                    Seq = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ReceivedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Reason = table.Column<byte>(type: "tinyint", nullable: false),
                    Protocol = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MessageType = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    EndpointName = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    HostId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SentUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProtocolMajor = table.Column<int>(type: "int", nullable: false),
                    ProtocolMinor = table.Column<int>(type: "int", nullable: false),
                    Headers = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Body = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    Size = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Parked", x => x.Seq);
                });

            migrationBuilder.CreateTable(
                name: "SagaTombstones",
                columns: table => new
                {
                    EndpointName = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    SagaId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SagaTombstones", x => new { x.EndpointName, x.SagaId });
                });

            migrationBuilder.CreateTable(
                name: "TimeoutHistory",
                columns: table => new
                {
                    TimeoutId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    EventType = table.Column<byte>(type: "tinyint", nullable: false),
                    OperationKey = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    ReceivedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SentUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DueUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    OperationId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true, collation: "Latin1_General_100_BIN2"),
                    Reason = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    RequestedChange = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TimeoutHistory", x => new { x.TimeoutId, x.Version, x.EventType, x.OperationKey })
                        .Annotation("SqlServer:Clustered", false);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ActiveTimeouts_EndpointName_SagaId",
                table: "ActiveTimeouts",
                columns: new[] { "EndpointName", "SagaId" });

            migrationBuilder.CreateIndex(
                name: "IX_ActiveTimeouts_EndpointName_State_DueUtc",
                table: "ActiveTimeouts",
                columns: new[] { "EndpointName", "State", "DueUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ActiveTimeouts_State_DueUtc",
                table: "ActiveTimeouts",
                columns: new[] { "State", "DueUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ActiveTimeouts_State_TerminalUtc",
                table: "ActiveTimeouts",
                columns: new[] { "State", "TerminalUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_EndpointInstances_LastReceivedUtc",
                table: "EndpointInstances",
                column: "LastReceivedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Operations_CreatedUtc",
                table: "Operations",
                column: "CreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Operations_TimeoutId_Status",
                table: "Operations",
                columns: new[] { "TimeoutId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Parked_ReceivedUtc",
                table: "Parked",
                column: "ReceivedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SagaTombstones_CreatedUtc",
                table: "SagaTombstones",
                column: "CreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_TimeoutHistory_ReceivedUtc_TimeoutId",
                table: "TimeoutHistory",
                columns: new[] { "ReceivedUtc", "TimeoutId" })
                .Annotation("SqlServer:Clustered", true);

            // A repeated event inserts the same history key. The key skips the duplicate row instead of failing the batch of the writer that lost the race.
            // The option cannot be altered on a key, so the key is created again while the table is empty.
            migrationBuilder.Sql("ALTER TABLE {schema}.[TimeoutHistory] DROP CONSTRAINT [PK_TimeoutHistory];");
            migrationBuilder.Sql("ALTER TABLE {schema}.[TimeoutHistory] ADD CONSTRAINT [PK_TimeoutHistory] PRIMARY KEY NONCLUSTERED ([TimeoutId], [Version], [EventType], [OperationKey]) WITH (IGNORE_DUP_KEY = ON);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ActiveTimeouts");

            migrationBuilder.DropTable(
                name: "ComponentState");

            migrationBuilder.DropTable(
                name: "EndpointInstances");

            migrationBuilder.DropTable(
                name: "Leases");

            migrationBuilder.DropTable(
                name: "Operations");

            migrationBuilder.DropTable(
                name: "Parked");

            migrationBuilder.DropTable(
                name: "SagaTombstones");

            migrationBuilder.DropTable(
                name: "TimeoutHistory");
        }
    }
}
