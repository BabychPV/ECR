using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Історія завершених запусків фонових задач (<c>itg.JobRunHistory</c>) — джерело статистики продуктивності
    /// (екран «Jobs», вкладка «Statistics»). Журнал <c>itg.JobProgress</c> не змінюється.
    /// </summary>
    public partial class JST01JobRunHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "JobRunHistory",
                schema: "itg",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    JobId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    JobCode = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    State = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Attempt = table.Column<int>(type: "int", nullable: true),
                    CreatedByUserId = table.Column<int>(type: "int", nullable: true),
                    DocumentId = table.Column<long>(type: "bigint", nullable: true),
                    TargetKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobRunHistory", x => x.Id)
                        .Annotation("SqlServer:Clustered", false);
                });

            migrationBuilder.CreateIndex(
                name: "CIX_JobRunHistory_FinishedAt",
                schema: "itg",
                table: "JobRunHistory",
                columns: new[] { "FinishedAt", "Id" })
                .Annotation("SqlServer:Clustered", true);

            // Стартове наповнення з журналу: те, що в ньому ще лежить (до 30 діб; успішна рутина — доба), щоб
            // вкладка «Statistics» не була порожня в день оновлення. Лише запуски, що СТАРТУВАЛИ (Attempt ≥ 1) і
            // вже закриті: скасовані в черзі тривалості не мають. Далі історію пише завершення кожного запуску.
            migrationBuilder.Sql(
                """
                INSERT INTO itg.JobRunHistory
                    (JobId, JobCode, [State], StartedAt, FinishedAt, CreatedAt, Attempt, CreatedByUserId, DocumentId, TargetKey)
                SELECT JobId, JobCode, [State], StartedAt, UpdatedAt, CreatedAt, Attempt, CreatedByUserId, DocumentId, TargetKey
                FROM itg.JobProgress
                WHERE [State] IN (N'Succeeded', N'Failed', N'Cancelled') AND Attempt >= 1 AND UpdatedAt >= StartedAt
                ORDER BY UpdatedAt;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "JobRunHistory",
                schema: "itg");
        }
    }
}
