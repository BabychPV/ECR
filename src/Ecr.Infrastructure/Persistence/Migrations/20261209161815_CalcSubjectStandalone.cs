using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CalcSubjectStandalone : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_CalculationRun_Current",
                schema: "calc",
                table: "CalculationRun");

            // ⛔ NOT NULL → NULL сирим ALTER, а не AlterColumn EF: ослаблення обмеження — лише метадані, SQL Server дозволяє його і
            // для колонки в індексах (IX_CalculationRun_Project_FinishedAt, FK_CR_Project), тож нічого не перебудовується на
            // мільйонах прогонів. Наявні рядки зберігають ProjectId (upgrade-safe).
            migrationBuilder.Sql("ALTER TABLE calc.CalculationRun ALTER COLUMN ProjectId int NULL;");

            migrationBuilder.AddColumn<int>(
                name: "CalcSubjectId",
                schema: "calc",
                table: "CalculationRun",
                type: "int",
                nullable: true);

            // ⛔ Те саме для calc.CalculationResult.DocumentId: колонка є в IX_CalculationResult_Lookup (EF) і в індексах, які
            // ставить 07-partition-tables.sql (IX_CalculationResult_DocRun, IX_CalculationResult_Version). AlterColumn EF зняв
            // би й перебудував індекс EF офлайн на всій партиційованій таблиці; ALTER … NULL проходить без перебудови (5074
            // буває лише в бік NOT NULL). Наявні документні результати зберігають DocumentId.
            migrationBuilder.Sql("ALTER TABLE calc.CalculationResult ALTER COLUMN DocumentId bigint NULL;");

            migrationBuilder.AddColumn<int>(
                name: "CalcSubjectId",
                schema: "calc",
                table: "CalculationResult",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CalcSubject",
                schema: "calc",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    DataSourceId = table.Column<int>(type: "int", nullable: false),
                    SourceQuery = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RowKeyColumns = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    DateColumn = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true),
                    MethodologyId = table.Column<int>(type: "int", nullable: false),
                    Grain = table.Column<byte>(type: "tinyint", nullable: false),
                    SourceProjectId = table.Column<int>(type: "int", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true)
                        .Annotation("Relational:DefaultConstraintName", "DF_CalcSubject_IsActive")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubject", x => x.Id);
                    table.CheckConstraint("CK_CalcSubject_Grain", "[Grain] IN (1, 2, 3)");
                    table.ForeignKey(
                        name: "FK_CalcSubject_DataSource",
                        column: x => x.DataSourceId,
                        principalSchema: "ext",
                        principalTable: "DataSource",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CalcSubject_Methodology",
                        column: x => x.MethodologyId,
                        principalSchema: "calc",
                        principalTable: "Methodology",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CalcSubject_SourceProject",
                        column: x => x.SourceProjectId,
                        principalSchema: "doc",
                        principalTable: "Project",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectPeriod",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    PeriodKey = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<byte>(type: "tinyint", nullable: false),
                    LastRunId = table.Column<long>(type: "bigint", nullable: true),
                    SourceRows = table.Column<int>(type: "int", nullable: false),
                    ResultRows = table.Column<int>(type: "int", nullable: false),
                    CompositionStamp = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    CalculatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ApprovedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ApprovedByUserId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectPeriod", x => new { x.CalcSubjectId, x.PeriodKey });
                    table.CheckConstraint("CK_CalcSubjectPeriod_Status", "[Status] IN (0, 1)");
                    table.ForeignKey(
                        name: "FK_CalcSubjectPeriod_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CalculationRun_CalcSubject",
                schema: "calc",
                table: "CalculationRun",
                columns: new[] { "CalcSubjectId", "PeriodKey" },
                filter: "[CalcSubjectId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_CalculationRun_Current",
                schema: "calc",
                table: "CalculationRun",
                columns: new[] { "ProjectId", "PeriodKey", "DocumentId", "CalcSubjectId" },
                unique: true,
                filter: "[Status] = 'Current'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CalculationRun_Owner",
                schema: "calc",
                table: "CalculationRun",
                sql: "([ProjectId] IS NOT NULL AND [CalcSubjectId] IS NULL) OR ([ProjectId] IS NULL AND [CalcSubjectId] IS NOT NULL)");

            // ✎ fx-calc-subject-followups AC-5 (WINDOW-NEXT р.8): calc.CalculationResult — найбільша таблиця live, а вікно оновлення
            // тримає її під блокуванням схеми. Тому (1) індекс суб'єкта — ONLINE там, де редакція вміє (Enterprise/Developer/Azure;
            // на Standard/Express — офлайн, як D463RawDataReadIndexes), і з перевіркою наявності; (2) CHECK власника — WITH NOCHECK:
            // без скану мільйонів рядків, бо наявні рядки задовольняють його за побудовою (DocumentId був NOT NULL, CalcSubjectId —
            // нова порожня колонка); нові рядки CHECK перевіряє так само. Довіру обмеженню (is_not_trusted = 0) за бажання
            // повертає окремий крок поза вікном — CalcSubjectIssues.ValidateOwnerConstraintsSql. Модель і знімок не змінюються.
            migrationBuilder.Sql(CreateSubjectResultIndexSql(D463RawDataReadIndexes.EngineEditionExpression));

            // EXEC: в ідемпотентному migration.sql усе йде одним пакетом, і пряме посилання на щойно додану колонку не компілюється.
            migrationBuilder.Sql("""
                EXEC(N'ALTER TABLE calc.CalculationResult WITH NOCHECK ADD CONSTRAINT CK_CRes_Owner
                    CHECK (([DocumentId] IS NOT NULL AND [CalcSubjectId] IS NULL) OR ([DocumentId] IS NULL AND [CalcSubjectId] IS NOT NULL))');
                """);

            migrationBuilder.CreateIndex(
                name: "UX_CalcSubject_Code",
                schema: "calc",
                table: "CalcSubject",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubjectPeriod_LastRun",
                schema: "calc",
                table: "CalcSubjectPeriod",
                column: "LastRunId");

            migrationBuilder.AddForeignKey(
                name: "FK_CR_CalcSubject",
                schema: "calc",
                table: "CalculationRun",
                column: "CalcSubjectId",
                principalSchema: "calc",
                principalTable: "CalcSubject",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <summary>T-SQL індексу результатів суб'єкта: ONLINE для редакцій 3/5/8, інакше офлайн; повторно не створює.</summary>
        /// <param name="engineEdition">Вираз T-SQL типу <c>int</c> (<see cref="D463RawDataReadIndexes.EngineEditionExpression"/> або літерал у тесті).</param>
        /// <returns>Текст T-SQL.</returns>
        public static string CreateSubjectResultIndexSql(string engineEdition)
            => $"""
                DECLARE @csEdition int = {engineEdition};
                DECLARE @csCreate nvarchar(max) =
                      N'CREATE NONCLUSTERED INDEX IX_CalculationResult_Subject ON calc.CalculationResult (PeriodKey, CalcSubjectId, CalculationRunId) '
                    + N'INCLUDE (MethodologyVersionId, SourceRowKey, OutputCode, Value, UnitId, Kind) WHERE [CalcSubjectId] IS NOT NULL'
                    + CASE WHEN @csEdition IN (3, 5, 8) THEN N' WITH (ONLINE = ON)' ELSE N'' END
                    + N';';
                IF INDEXPROPERTY(OBJECT_ID(N'calc.CalculationResult'), N'IX_CalculationResult_Subject', 'IndexID') IS NULL
                    EXEC sys.sp_executesql @csCreate;
                """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Дані суб'єктів зникають разом зі схемою: результати, стани періодів, прогони (кроків, входів і проблем прогін
            // суб'єкта не пише).
            migrationBuilder.Sql("""
                DELETE FROM calc.CalculationResult WHERE CalcSubjectId IS NOT NULL;
                DELETE FROM calc.CalcSubjectPeriod;
                DELETE FROM calc.CalculationRun WHERE CalcSubjectId IS NOT NULL;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_CR_CalcSubject",
                schema: "calc",
                table: "CalculationRun");

            migrationBuilder.DropTable(
                name: "CalcSubjectPeriod",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubject",
                schema: "calc");

            migrationBuilder.DropIndex(
                name: "IX_CalculationRun_CalcSubject",
                schema: "calc",
                table: "CalculationRun");

            migrationBuilder.DropIndex(
                name: "UX_CalculationRun_Current",
                schema: "calc",
                table: "CalculationRun");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CalculationRun_Owner",
                schema: "calc",
                table: "CalculationRun");

            migrationBuilder.DropIndex(
                name: "IX_CalculationResult_Subject",
                schema: "calc",
                table: "CalculationResult");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CRes_Owner",
                schema: "calc",
                table: "CalculationResult");

            migrationBuilder.DropColumn(
                name: "CalcSubjectId",
                schema: "calc",
                table: "CalculationRun");

            migrationBuilder.DropColumn(
                name: "CalcSubjectId",
                schema: "calc",
                table: "CalculationResult");

            // ⚠ ProjectId і DocumentId лишаються NULL-допустимими: назад у NOT NULL SQL Server не пускає колонку з індексами
            // (5074), а перебудова індексів 07-partition-tables.sql тут була б більшою шкодою, ніж допустима порожнеча, якої
            // після видалення вище вже немає.
            migrationBuilder.CreateIndex(
                name: "UX_CalculationRun_Current",
                schema: "calc",
                table: "CalculationRun",
                columns: new[] { "ProjectId", "PeriodKey", "DocumentId" },
                unique: true,
                filter: "[Status] = 'Current'");
        }
    }
}
