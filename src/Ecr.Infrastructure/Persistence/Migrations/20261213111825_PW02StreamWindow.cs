using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ project-window (план 12.12, етап 4, M2): фундамент «PI під вікном проєкту». <c>calc.CalcSubjectSourceProject</c>
    /// (проєкт-джерело документів суб'єкта на рік, рішення 15-A), <c>calc.CalcSubjectIssue</c> (розбіжності місяців без
    /// запуску), журнал повернення місяця в роботу в <c>calc.CalcSubjectPeriod</c>, <c>doc.Project.StreamEnforcement</c>
    /// і функція <c>calc.fn_StreamOwner</c> (власник місяця потоку, §7.2).
    /// </summary>
    /// <remarks>
    /// ⛔ Жодної зміни поведінки: <c>StreamEnforcement = 0</c> на всіх проєктах; чинний <c>calc.CalcSubject.SourceProjectId</c>
    /// КОПІЮЄТЬСЯ в запис на рік його проєкту (<c>doc.Project.[Year]</c>, інакше рік <c>PeriodStart</c>), сама колонка
    /// лишається й читається як доти (перемикання читання — окрема порція, §7.7). <c>calc.CalcSubjectProjectFilter</c>
    /// не чіпається (13-A — після звіту).
    /// <para>
    /// ⚠ Перенесення й функція — динамічним SQL (<c>EXEC(N'…')</c>): в ідемпотентному скрипті блок компілюється й тоді, коли
    /// міграцію вже застосовано, а колонку <c>SourceProjectId</c> наступний реліз прибере (урок PW01);
    /// <c>CREATE FUNCTION</c> мусить бути єдиним оператором пакета. <c>Down</c> нічого не читає: старі колонки на місці.
    /// </para>
    /// </remarks>
    public partial class PW02StreamWindow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "StreamEnforcement",
                schema: "doc",
                table: "Project",
                type: "tinyint",
                nullable: false,
                defaultValueSql: "0")
                .Annotation("Relational:DefaultConstraintName", "DF_Project_StreamEnforcement");

            migrationBuilder.AddColumn<string>(
                name: "ReopenReason",
                schema: "calc",
                table: "CalcSubjectPeriod",
                type: "nvarchar(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReopenedAt",
                schema: "calc",
                table: "CalcSubjectPeriod",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReopenedByUserId",
                schema: "calc",
                table: "CalcSubjectPeriod",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CalcSubjectIssue",
                schema: "calc",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    PeriodKey = table.Column<int>(type: "int", nullable: false),
                    RowKey = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    DetectedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Details = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectIssue", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CalcSubjectIssue_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectSourceProject",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    Year = table.Column<short>(type: "smallint", nullable: false),
                    ProjectId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectSourceProject", x => new { x.CalcSubjectId, x.Year });
                    table.CheckConstraint("CK_CalcSubjectSourceProject_Year", "[Year] BETWEEN 1900 AND 9999");
                    table.ForeignKey(
                        name: "FK_CalcSubjectSourceProject_Project",
                        column: x => x.ProjectId,
                        principalSchema: "doc",
                        principalTable: "Project",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CalcSubjectSourceProject_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Project_StreamEnforcement",
                schema: "doc",
                table: "Project",
                sql: "StreamEnforcement IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubjectIssue_Period",
                schema: "calc",
                table: "CalcSubjectIssue",
                columns: new[] { "CalcSubjectId", "PeriodKey" });

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubjectSourceProject_Project",
                schema: "calc",
                table: "CalcSubjectSourceProject",
                column: "ProjectId");

            // Перенесення: чинне джерело документів суб'єкта → запис на рік його проєкту. Ідемпотентно (NOT EXISTS).
            migrationBuilder.Sql(
                """
                EXEC(N'INSERT INTO calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId)
                       SELECT s.Id, COALESCE(p.[Year], YEAR(p.PeriodStart)), s.SourceProjectId
                         FROM calc.CalcSubject AS s
                         JOIN doc.Project AS p ON p.Id = s.SourceProjectId
                        WHERE s.SourceProjectId IS NOT NULL
                          AND NOT EXISTS (SELECT 1 FROM calc.CalcSubjectSourceProject AS x
                                           WHERE x.CalcSubjectId = s.Id AND x.[Year] = COALESCE(p.[Year], YEAR(p.PeriodStart)));');
                """);

            // SQL-відповідник StreamOwner.OwnerOf (§7.2): єдина прив'язка потоку, у дати проєкту якої (PeriodStart…PeriodEnd
            // включно, без зміщень) потрапляє перший день місяця; жодної або кілька — NULL. Ключ, що не є місяцем, — NULL
            // (TRY_CONVERT). Один RETURN без побічних ефектів (інлайниться).
            migrationBuilder.Sql(
                """
                EXEC(N'CREATE OR ALTER FUNCTION calc.fn_StreamOwner (@CalcSubjectId int, @PeriodKey int)
                RETURNS int
                AS
                BEGIN
                    RETURN (SELECT CASE WHEN COUNT(*) = 1 THEN MIN(l.ProjectId) END
                              FROM calc.CalcSubjectProject AS l
                              JOIN doc.Project AS p ON p.Id = l.ProjectId
                             WHERE l.CalcSubjectId = @CalcSubjectId
                               AND TRY_CONVERT(date, CONVERT(char(8), (@PeriodKey * 100) + 1), 112) BETWEEN p.PeriodStart AND p.PeriodEnd);
                END');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS calc.fn_StreamOwner;");

            migrationBuilder.DropTable(
                name: "CalcSubjectIssue",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectSourceProject",
                schema: "calc");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Project_StreamEnforcement",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropColumn(
                name: "StreamEnforcement",
                schema: "doc",
                table: "Project")
                .Annotation("Relational:DefaultConstraintName", "DF_Project_StreamEnforcement");

            migrationBuilder.DropColumn(
                name: "ReopenReason",
                schema: "calc",
                table: "CalcSubjectPeriod");

            migrationBuilder.DropColumn(
                name: "ReopenedAt",
                schema: "calc",
                table: "CalcSubjectPeriod");

            migrationBuilder.DropColumn(
                name: "ReopenedByUserId",
                schema: "calc",
                table: "CalcSubjectPeriod");
        }
    }
}
