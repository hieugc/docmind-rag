using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocMind.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddChatRerankEval : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "chat_messages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    CitationsJson = table.Column<string>(type: "jsonb", nullable: true),
                    MetricsJson = table.Column<string>(type: "jsonb", nullable: true),
                    TokenEstimate = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_messages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "chat_sessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    NotebookId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_sessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "eval_runs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RerankEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    TopK = table.Column<int>(type: "integer", nullable: false),
                    RecallAtK = table.Column<double>(type: "double precision", nullable: false),
                    MeanReciprocalRank = table.Column<double>(type: "double precision", nullable: false),
                    AvgRetrievalMs = table.Column<double>(type: "double precision", nullable: false),
                    ReportJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_eval_runs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_chat_messages_TenantId_SessionId_CreatedAtUtc",
                table: "chat_messages",
                columns: new[] { "TenantId", "SessionId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_sessions_TenantId_NotebookId_UpdatedAtUtc",
                table: "chat_sessions",
                columns: new[] { "TenantId", "NotebookId", "UpdatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_eval_runs_TenantId_CreatedAtUtc",
                table: "eval_runs",
                columns: new[] { "TenantId", "CreatedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "chat_messages");

            migrationBuilder.DropTable(
                name: "chat_sessions");

            migrationBuilder.DropTable(
                name: "eval_runs");
        }
    }
}
