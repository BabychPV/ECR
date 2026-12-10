using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ fx-calc-subject-followups AC-7: відхилені рядки суб'єкта розрахунку — справжні рядки <c>calc.CalculationIssue</c>
    /// прогону (власник <c>CalcSubjectId</c>, без документа й таблиці; причина — <c>Reason</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Як <c>CalcSubjectStandalone</c>: <c>DocumentId</c>/<c>TableDefId</c> → NULL сирим <c>ALTER</c> (лише метадані; EF
    /// перебудував би <c>IX_CalculationIssue_Address</c>), нові колонки NULL — метадані, CHECK власника — <c>WITH NOCHECK</c>
    /// (наявні рядки задовольняють його за побудовою). Індекс суб'єкта — на малій таблиці поточних проблем.
    /// </remarks>
    public partial class CalcSubjectIssues : Migration
    {
        /// <summary>
        /// Окрема перевірка поза вікном оновлення (AC-5): повертає довіру CHECK власника обох таблиць, скануючи їх. Міграція її
        /// не виконує; запуск — за потреби, у тихий час (<c>sqlcmd -I -b</c>). Падіння 547 означає рядок без рівно одного власника.
        /// </summary>
        public const string ValidateOwnerConstraintsSql = """
            ALTER TABLE calc.CalculationResult WITH CHECK CHECK CONSTRAINT CK_CRes_Owner;
            ALTER TABLE calc.CalculationIssue WITH CHECK CHECK CONSTRAINT CK_CIssue_Owner;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE calc.CalculationIssue ALTER COLUMN DocumentId bigint NULL;");
            migrationBuilder.Sql("ALTER TABLE calc.CalculationIssue ALTER COLUMN TableDefId int NULL;");

            migrationBuilder.AddColumn<int>(
                name: "CalcSubjectId",
                schema: "calc",
                table: "CalculationIssue",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                schema: "calc",
                table: "CalculationIssue",
                type: "nvarchar(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CalculationIssue_Subject",
                schema: "calc",
                table: "CalculationIssue",
                columns: new[] { "CalcSubjectId", "PeriodKey" },
                filter: "[CalcSubjectId] IS NOT NULL");

            // EXEC: в ідемпотентному migration.sql усе йде одним пакетом, і пряме посилання на щойно додану колонку не компілюється.
            migrationBuilder.Sql("""
                EXEC(N'ALTER TABLE calc.CalculationIssue WITH NOCHECK ADD CONSTRAINT CK_CIssue_Owner
                    CHECK (([DocumentId] IS NOT NULL AND [TableDefId] IS NOT NULL AND [CalcSubjectId] IS NULL)
                        OR ([DocumentId] IS NULL AND [TableDefId] IS NULL AND [CalcSubjectId] IS NOT NULL))');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Проблеми суб'єктів зникають разом із колонкою власника (прогони суб'єктів — Down CalcSubjectStandalone).
            migrationBuilder.Sql("DELETE FROM calc.CalculationIssue WHERE CalcSubjectId IS NOT NULL;");

            migrationBuilder.DropIndex(
                name: "IX_CalculationIssue_Subject",
                schema: "calc",
                table: "CalculationIssue");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CIssue_Owner",
                schema: "calc",
                table: "CalculationIssue");

            migrationBuilder.DropColumn(
                name: "CalcSubjectId",
                schema: "calc",
                table: "CalculationIssue");

            migrationBuilder.DropColumn(
                name: "Reason",
                schema: "calc",
                table: "CalculationIssue");

            // ⚠ DocumentId і TableDefId лишаються NULL-допустимими (як у CalcSubjectStandalone): назад у NOT NULL SQL Server не
            // пускає колонку з індексом (5074), а рядків без них після видалення вище вже немає.
        }
    }
}
