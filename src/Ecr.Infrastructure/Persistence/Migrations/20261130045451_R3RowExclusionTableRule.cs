using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ R3 row-active-condition F2 (AC-1, AC-3): правило таблиці «Rows excluded when» — <c>cfg.TableDef.RowExclusionJson</c>
    /// у версії шаблону, і разове заповнення ОПУБЛІКОВАНИХ/застарілих версій поточною поведінкою (паритет).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Заповнення (DESIGN §3.4, §9, §10.2 п.1): таблиця з активними прив'язками, де ВСІ прив'язані методології мають ОДНАКОВИЙ
    /// ненульовий прапорець D-425 <c>РЕЄСТР:ЗАПИС</c>, а в таблиці РІВНО ОДНА жива колонка з цим довідником, отримує
    /// <c>{"statusColumn":&lt;код&gt;,"counted":[&lt;Id запису&gt;],"emptyExcluded":true,"statusRequired":false}</c> — те саме, що
    /// сьогодні розв'язує <c>RowActivityFilterSource</c> (реєстр за кодом, запис за кодом, не видалений). Розбіжні фільтри,
    /// кілька колонок статусу, невідомий реєстр/запис — без правила (лишаються перевизначеннями методологій). HSE400 (без
    /// прапорця) — без правила.
    /// </para>
    /// <para>
    /// ⛔ Чернетки (<c>Status = 0</c>) НЕ чіпаються (чернетка людини «1.1.1.9999 land-owner is editing»; AC-7): правило там
    /// задає адміністратор, а клон опублікованої версії успадковує його сам. <c>statusRequired = false</c> скрізь — обов'язковість
    /// статусу лише новою версією (AC-7).
    /// </para>
    /// <para>
    /// Ідемпотентно: лише <c>RowExclusionJson IS NULL</c>; <c>EXEC(N'…')</c> — у скрипті <c>--idempotent</c> колонки ще немає на
    /// момент компіляції пакета. Розрахунок поля не читає (версія-скрипт — <c>active when</c>, legacy без прапорця — правило
    /// таблиці, а заповнено лише таблиці, де прапорець є у ВСІХ), тож числа не змінюються.
    /// </para>
    /// </remarks>
    public partial class R3RowExclusionTableRule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RowExclusionJson",
                schema: "cfg",
                table: "TableDef",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.Sql("""
                EXEC(N'
                ;WITH Bound AS (
                    SELECT b.TableDefId,
                           COUNT(DISTINCT ISNULL(m.RowActivityFilter, N''<null>'')) AS Filters,
                           MAX(m.RowActivityFilter) AS Filter,
                           SUM(CASE WHEN m.RowActivityFilter IS NULL THEN 1 ELSE 0 END) AS WithoutFilter
                      FROM cfg.CalculationBinding b
                      JOIN calc.Methodology m ON m.Id = b.MethodologyId
                     WHERE b.IsActive = 1
                     GROUP BY b.TableDefId
                ),
                Agreed AS (
                    SELECT bd.TableDefId,
                           LEFT(bd.Filter, CHARINDEX(N'':'', bd.Filter) - 1) AS RegistryCode,
                           SUBSTRING(bd.Filter, CHARINDEX(N'':'', bd.Filter) + 1, 4000) AS EntryCode
                      FROM Bound bd
                     WHERE bd.Filters = 1 AND bd.WithoutFilter = 0 AND bd.Filter IS NOT NULL
                       AND CHARINDEX(N'':'', bd.Filter) > 1
                ),
                Resolved AS (
                    SELECT a.TableDefId, r.Id AS RegistryDefId,
                           (SELECT TOP (1) e.Id FROM dic.RegistryEntry e
                             WHERE e.RegistryDefId = r.Id AND e.Code = a.EntryCode AND e.IsDeleted = 0
                             ORDER BY e.Id) AS EntryId
                      FROM Agreed a
                      JOIN cfg.RegistryDef r ON r.Code = a.RegistryCode
                ),
                StatusColumn AS (
                    SELECT rs.TableDefId, rs.EntryId, MIN(c.Code) AS ColumnCode, COUNT(*) AS Columns
                      FROM Resolved rs
                      JOIN cfg.ColumnDef c ON c.TableDefId = rs.TableDefId AND c.IsDeleted = 0 AND c.LookupRegistryDefId = rs.RegistryDefId
                     WHERE rs.EntryId IS NOT NULL
                     GROUP BY rs.TableDefId, rs.EntryId
                )
                UPDATE t
                   SET t.RowExclusionJson = CONCAT(
                         N''{"statusColumn":"'', STRING_ESCAPE(sc.ColumnCode, ''json''),
                         N''","counted":['', CAST(sc.EntryId AS nvarchar(20)),
                         N''],"emptyExcluded":true,"statusRequired":false}'')
                  FROM cfg.TableDef t
                  JOIN StatusColumn sc ON sc.TableDefId = t.Id AND sc.Columns = 1
                  JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
                  JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
                 WHERE t.RowExclusionJson IS NULL
                   AND t.IsDeleted = 0
                   AND v.Status <> 0;
                ');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RowExclusionJson",
                schema: "cfg",
                table: "TableDef");
        }
    }
}
