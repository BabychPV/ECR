using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ no-hardcode PR11 (огляд L #1286; людина 14.12: «надалі ми не маємо мати хардкоду»): роль рядка в розрахунку таблиці
    /// «місяці в колонках» — поле даних <c>cfg.RowDef.CalculationRole</c>. ОДНОРАЗОВО переносить колишнє правило коду в дані:
    /// рядок із колишнім префіксом розрахункового (<c>MonthColumnArgumentsModule.CalculatedRowPrefix</c> до PR11) у таблиці
    /// розкладки «місяці в колонках» — розрахунковий (1), колишня ціль правила «нульова молекулярна вага»
    /// (<c>ZeroMolecularWeightRow</c> до PR11) — розрахунковий-запобіжник (2). Код далі цих імен не знає.
    /// </summary>
    /// <remarks>
    /// Тригер <c>TR_RowDef_Immutable</c> не заморожує нового поля (воно не структурне) — оновлюються всі версії, як і колишнє
    /// правило діяло на всі. Повторний прогін — 0 змін (лише рядки з роллю 0). EXEC — бо в ідемпотентному скрипті пакет
    /// компілюється, коли колонки ще немає (<see cref="NH01ExportNamesData.Deferred"/>).
    /// </remarks>
    public partial class NH11RowCalculationRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "CalculationRole",
                schema: "cfg",
                table: "RowDef",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0)
                .Annotation("Relational:DefaultConstraintName", "DF_RowDef_CalcRole");

            migrationBuilder.Sql(NH01ExportNamesData.Deferred(BackfillSql));
        }

        /// <summary>Одноразове перенесення колишнього правила коду в дані (див. опис класу).</summary>
        internal const string BackfillSql = """
            UPDATE r
               SET r.CalculationRole = CASE WHEN r.RowKey = N'F_MolecularWeight' THEN 2 ELSE 1 END
              FROM cfg.RowDef AS r
              JOIN cfg.TableDef AS t ON t.Id = r.TableDefId
             WHERE t.LayoutKind = 0
               AND r.RowKey LIKE N'F[_]_%'
               AND r.CalculationRole = 0;
            """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CalculationRole",
                schema: "cfg",
                table: "RowDef")
                .Annotation("Relational:DefaultConstraintName", "DF_RowDef_CalcRole");
        }
    }
}
