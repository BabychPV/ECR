using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ project-window (план 12.12, етап 2, M1): вікно проєкту наживо. <c>doc.Project.YearGraceOffsetDays</c> →
    /// <c>WindowOffsetDays int NULL</c> (NULL — «як у системі», <c>Projects.WindowOffsetDays</c>); власник проєкту;
    /// колонки правила шаблону в проєкті (<c>doc.ProjectTemplate</c>); журнал <c>doc.ProjectWindowChange</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Жодної зміни поведінки: кожен наявний проєкт отримує СВОЄ чинне число як власне (зміна системного типового його
    /// не зрушить). Від'ємне число й доти діяло як 0 (<c>Math.Max(0, …)</c> у всіх відліках) — переноситься нулем, щоб
    /// пройти CHECK. <c>RuleKind = 2</c> («усе вікно — річні дані») — там, де шаблон має <c>cfg.Template.YearEditWindow = 1</c>
    /// у помісячному проєкті; правило ще ніхто не читає (наступна порція етапу 2).
    /// <para>
    /// ⚠ Перенесення — динамічним SQL (<c>EXEC(N'…')</c>): в ідемпотентному скрипті блок компілюється й тоді, коли міграцію
    /// вже застосовано, а колонки <c>YearGraceOffsetDays</c> тоді вже немає.
    /// </para>
    /// </remarks>
    public partial class PW01ProjectWindow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "WindowOffsetDays",
                schema: "doc",
                table: "Project",
                type: "int",
                nullable: true);

            migrationBuilder.Sql(
                """
                EXEC(N'UPDATE doc.Project
                          SET WindowOffsetDays = CASE WHEN YearGraceOffsetDays < 0 THEN 0
                                                      WHEN YearGraceOffsetDays > 3660 THEN 3660
                                                      ELSE YearGraceOffsetDays END;');
                """);

            migrationBuilder.DropColumn(
                name: "YearGraceOffsetDays",
                schema: "doc",
                table: "Project")
                .Annotation("Relational:DefaultConstraintName", "DF_Project_YearGrace");

            migrationBuilder.AddColumn<int>(
                name: "PeriodPolicyId",
                schema: "doc",
                table: "ProjectTemplate",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "RuleKind",
                schema: "doc",
                table: "ProjectTemplate",
                type: "tinyint",
                nullable: false,
                defaultValueSql: "0")
                .Annotation("Relational:DefaultConstraintName", "DF_ProjectTemplate_RuleKind");

            migrationBuilder.AddColumn<int>(
                name: "WindowOffsetDays",
                schema: "doc",
                table: "ProjectTemplate",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "YearEndAutoReopen",
                schema: "doc",
                table: "ProjectTemplate",
                type: "bit",
                nullable: true);

            migrationBuilder.Sql(
                """
                EXEC(N'UPDATE pt
                          SET RuleKind = 2
                         FROM doc.ProjectTemplate AS pt
                         JOIN cfg.Template AS t ON t.Id = pt.TemplateId
                         JOIN doc.Project AS p ON p.Id = pt.ProjectId
                        WHERE t.YearEditWindow = 1 AND p.PeriodKind = 0;');
                """);

            migrationBuilder.AddColumn<int>(
                name: "OwnerUserId",
                schema: "doc",
                table: "Project",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProjectWindowChange",
                schema: "doc",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    OldOffsetDays = table.Column<int>(type: "int", nullable: true),
                    NewOffsetDays = table.Column<int>(type: "int", nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    ChangedByUserId = table.Column<int>(type: "int", nullable: false),
                    ChangedAtUtc = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectWindowChange", x => x.Id);
                    table.CheckConstraint("CK_ProjectWindowChange_Offsets", "(OldOffsetDays IS NULL OR OldOffsetDays >= 0) AND (NewOffsetDays IS NULL OR NewOffsetDays >= 0)");
                    table.CheckConstraint("CK_ProjectWindowChange_Reason", "LEN(Reason) > 0");
                    table.ForeignKey(
                        name: "FK_ProjectWindowChange_Project",
                        column: x => x.ProjectId,
                        principalSchema: "doc",
                        principalTable: "Project",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProjectWindowChange_User",
                        column: x => x.ChangedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProjectTemplate_RuleKind",
                schema: "doc",
                table: "ProjectTemplate",
                sql: "RuleKind BETWEEN 0 AND 3");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProjectTemplate_RulePolicy",
                schema: "doc",
                table: "ProjectTemplate",
                sql: "(RuleKind = 1 AND PeriodPolicyId IS NOT NULL) OR (RuleKind <> 1 AND PeriodPolicyId IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProjectTemplate_WindowOffset",
                schema: "doc",
                table: "ProjectTemplate",
                sql: "WindowOffsetDays IS NULL OR WindowOffsetDays >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Project_WindowOffset",
                schema: "doc",
                table: "Project",
                sql: "WindowOffsetDays IS NULL OR WindowOffsetDays BETWEEN 0 AND 3660");

            migrationBuilder.CreateIndex(
                name: "IX_ProjectWindowChange_Project",
                schema: "doc",
                table: "ProjectWindowChange",
                columns: new[] { "ProjectId", "ChangedAtUtc" });

            migrationBuilder.AddForeignKey(
                name: "FK_Project_Owner",
                schema: "doc",
                table: "Project",
                column: "OwnerUserId",
                principalSchema: "sec",
                principalTable: "User",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ProjectTemplate_Policy",
                schema: "doc",
                table: "ProjectTemplate",
                column: "PeriodPolicyId",
                principalSchema: "doc",
                principalTable: "PeriodPolicy",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // ✎ Етап 2 (§14, рішення 24-A): разове заповнення власника наявних проєктів. Творець записаний лише в
            // aud.SecurityEvent (ResourceGrantsReplaced, причина CreateProjectOwnership / CloneProjectOwnership,
            // DetailsJson.projectId — ProjectOwnershipGrant). Береться НАЙРАНІША така подія; лише де OwnerUserId IS NULL
            // і користувач досі існує; зіпсований JSON пропускається (ISJSON). ⚠ aud.SecurityEvent створюють Sql-скрипти,
            // не EF: у базі лише з міграцій таблиці немає — тоді заповнювати нема з чого. Ідемпотентно.
            migrationBuilder.Sql(
                """
                IF OBJECT_ID(N'aud.SecurityEvent', N'U') IS NOT NULL
                    EXEC(N'UPDATE p
                              SET p.OwnerUserId = src.ChangedByUserId
                             FROM doc.Project AS p
                            CROSS APPLY (
                                   SELECT TOP (1) e.ChangedByUserId
                                     FROM aud.SecurityEvent AS e
                                    WHERE e.EventType = N''ResourceGrantsReplaced''
                                      AND ISJSON(e.DetailsJson) = 1
                                      AND JSON_VALUE(e.DetailsJson, ''$.reason'') IN (N''CreateProjectOwnership'', N''CloneProjectOwnership'')
                                      AND TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, ''$.projectId'')) = p.Id
                                    ORDER BY e.ChangedAt, e.Id
                                  ) AS src
                            WHERE p.OwnerUserId IS NULL
                              AND EXISTS (SELECT 1 FROM sec.[User] AS u WHERE u.Id = src.ChangedByUserId);');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Project_Owner",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropForeignKey(
                name: "FK_ProjectTemplate_Policy",
                schema: "doc",
                table: "ProjectTemplate");

            migrationBuilder.DropTable(
                name: "ProjectWindowChange",
                schema: "doc");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProjectTemplate_RuleKind",
                schema: "doc",
                table: "ProjectTemplate");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProjectTemplate_RulePolicy",
                schema: "doc",
                table: "ProjectTemplate");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProjectTemplate_WindowOffset",
                schema: "doc",
                table: "ProjectTemplate");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Project_WindowOffset",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropColumn(
                name: "PeriodPolicyId",
                schema: "doc",
                table: "ProjectTemplate");

            migrationBuilder.DropColumn(
                name: "RuleKind",
                schema: "doc",
                table: "ProjectTemplate")
                .Annotation("Relational:DefaultConstraintName", "DF_ProjectTemplate_RuleKind");

            migrationBuilder.DropColumn(
                name: "WindowOffsetDays",
                schema: "doc",
                table: "ProjectTemplate");

            migrationBuilder.DropColumn(
                name: "YearEndAutoReopen",
                schema: "doc",
                table: "ProjectTemplate");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                schema: "doc",
                table: "Project");

            migrationBuilder.AddColumn<int>(
                name: "YearGraceOffsetDays",
                schema: "doc",
                table: "Project",
                type: "int",
                nullable: false,
                defaultValue: 45)
                .Annotation("Relational:DefaultConstraintName", "DF_Project_YearGrace");

            // Назад — чинне число: своє, інакше системне типове (те, що проєкт успадковував), інакше 45.
            // ⚠ sys_ecr.SystemSetting створюють Sql-скрипти, не EF: у базі лише з міграцій (тести міграцій) таблиці немає —
            // тоді системного числа теж немає, і береться 45.
            migrationBuilder.Sql(
                """
                DECLARE @systemOffset int = NULL;
                IF OBJECT_ID(N'sys_ecr.SystemSetting', N'U') IS NOT NULL
                    EXEC sp_executesql
                        N'SELECT @value = TRY_CONVERT(int, s.Value) FROM sys_ecr.SystemSetting AS s
                           WHERE s.[Key] = N''Projects.WindowOffsetDays'';',
                        N'@value int OUTPUT',
                        @value = @systemOffset OUTPUT;
                EXEC sp_executesql
                    N'UPDATE doc.Project SET YearGraceOffsetDays = COALESCE(WindowOffsetDays, @systemOffset, 45);',
                    N'@systemOffset int',
                    @systemOffset = @systemOffset;
                """);

            migrationBuilder.DropColumn(
                name: "WindowOffsetDays",
                schema: "doc",
                table: "Project");
        }
    }
}
