using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql.Migrations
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
                    TimeoutId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    Rank = table.Column<byte>(type: "smallint", nullable: false),
                    State = table.Column<byte>(type: "smallint", nullable: false),
                    EndpointName = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SagaType = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    SagaId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    TimeoutType = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    DueUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RequestedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastChangedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TerminalUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ControlQueue = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    Routing = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    MessageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CorrelationValue = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    PayloadContentType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Payload = table.Column<byte[]>(type: "bytea", nullable: true),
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
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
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
                    EndpointName = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    HostId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProtocolMajor = table.Column<int>(type: "integer", nullable: false),
                    ProtocolMinor = table.Column<int>(type: "integer", nullable: false),
                    LastSentUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastReceivedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EndpointInstances", x => new { x.EndpointName, x.HostId });
                });

            migrationBuilder.CreateTable(
                name: "Leases",
                columns: table => new
                {
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Owner = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Leases", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "Operations",
                columns: table => new
                {
                    OperationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TimeoutId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<byte>(type: "smallint", nullable: false),
                    ExpectedVersion = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<byte>(type: "smallint", nullable: false),
                    Reason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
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
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReceivedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<byte>(type: "smallint", nullable: false),
                    Protocol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    MessageType = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    EndpointName = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    HostId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SentUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ProtocolMajor = table.Column<int>(type: "integer", nullable: false),
                    ProtocolMinor = table.Column<int>(type: "integer", nullable: false),
                    Headers = table.Column<string>(type: "text", nullable: false),
                    Body = table.Column<byte[]>(type: "bytea", nullable: false),
                    Size = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Parked", x => x.Seq);
                });

            migrationBuilder.CreateTable(
                name: "SagaTombstones",
                columns: table => new
                {
                    EndpointName = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SagaId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SagaTombstones", x => new { x.EndpointName, x.SagaId });
                });

            // The history table is partitioned by receive time, one partition a day, and the daily partitions are created by ingestion.
            // A partitioned table cannot be scaffolded, so the model describes the table and this statement creates it.
            migrationBuilder.Sql("""
                CREATE TABLE {schema}."TimeoutHistory" (
                    "TimeoutId" character varying(64) NOT NULL,
                    "Version" bigint NOT NULL,
                    "EventType" smallint NOT NULL,
                    "OperationKey" character varying(64) NOT NULL,
                    "ReceivedUtc" timestamp with time zone NOT NULL,
                    "SentUtc" timestamp with time zone NOT NULL,
                    "DueUtc" timestamp with time zone NULL,
                    "OperationId" character varying(64) NULL,
                    "Reason" character varying(256) NULL,
                    "RequestedChange" character varying(256) NULL,
                    CONSTRAINT "PK_TimeoutHistory" PRIMARY KEY ("ReceivedUtc", "TimeoutId", "Version", "EventType", "OperationKey")
                ) PARTITION BY RANGE ("ReceivedUtc");
                """);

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

            migrationBuilder.Sql("CREATE INDEX \"IX_TimeoutHistory_TimeoutId_Version\" ON {schema}.\"TimeoutHistory\" (\"TimeoutId\", \"Version\");");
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

            migrationBuilder.Sql("DROP TABLE {schema}.\"TimeoutHistory\";");
        }
    }
}
