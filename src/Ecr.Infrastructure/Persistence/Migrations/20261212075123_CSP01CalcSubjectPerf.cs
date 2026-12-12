using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ PERF-2 (аудит calc-perf): <c>calc.CalcSubjectSourceRow.AsOfTime = COALESCE(RowDate, SourceTime)</c> — обчислювана,
    /// НЕ збережена колонка (додавання — лише метадані, без перезапису таблиці) і індекс
    /// <c>IX_CalcSubjectSourceRow_AsOf (CalcSubjectId, AsOfTime) INCLUDE (SourceTime, RowDate, ValuesHash, SyncedAt)</c>:
    /// умова «станом на» довідкових потоків (<c>STREAMVALUE</c>, штамп входів) шукається індексом, а штамп береться з індексу без
    /// сторінок <c>ValuesJson</c>.
    /// </summary>
    /// <remarks>
    /// <para>⚠ Дані не змінюються: вираз той самий, що EF давав для <c>RowDate ?? SourceTime</c>, — штампи періодів і результати ті
    /// самі. Відкат (<c>Down</c>) — <c>DROP INDEX</c>, потім <c>DROP COLUMN</c>.</para>
    /// <para>
    /// ⛔ Індекс — сирим SQL, як <c>D577CalcStatusFailureIndex</c>: <c>ONLINE = ON</c> лише там, де він є (<c>EngineEdition</c> 3, 5,
    /// 8; на Standard і Express — офлайн), наявний індекс (повторний запуск після збою) нічого не ламає.
    /// </para>
    /// <para>⚠ Індекс на обчислюваній колонці: сеанс, що пише в таблицю, має <c>QUOTED_IDENTIFIER ON</c> і <c>ANSI_NULLS ON</c>
    /// (SqlClient — типово; <c>sqlcmd -I</c>).</para>
    /// <para>Модель (<c>CalcSubjectSourceRowConfiguration</c>) оголошує ту саму колонку й індекс — знімок збігається з базою.</para>
    /// </remarks>
    public partial class CSP01CalcSubjectPerf : Migration
    {
        /// <summary>Ім'я індексу.</summary>
        public const string IndexName = "IX_CalcSubjectSourceRow_AsOf";

        /// <summary>T-SQL, що створює індекс, якщо його ще немає (ONLINE, де він є).</summary>
        public const string CreateIndexSql = $"""
            DECLARE @csp01Edition int = CAST(SERVERPROPERTY('EngineEdition') AS int);
            DECLARE @csp01Online nvarchar(40) =
                CASE WHEN @csp01Edition IN (3, 5, 8) THEN N' WITH (ONLINE = ON)' ELSE N'' END;
            DECLARE @csp01Create nvarchar(max) =
                  N'CREATE NONCLUSTERED INDEX {IndexName} ON calc.CalcSubjectSourceRow (CalcSubjectId, AsOfTime) '
                + N'INCLUDE (SourceTime, RowDate, ValuesHash, SyncedAt)'
                + @csp01Online
                + N';';

            IF INDEXPROPERTY(OBJECT_ID(N'calc.CalcSubjectSourceRow'), N'{IndexName}', 'IndexID') IS NULL
                EXEC sys.sp_executesql @csp01Create;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AsOfTime",
                schema: "calc",
                table: "CalcSubjectSourceRow",
                type: "datetime2(3)",
                nullable: false,
                computedColumnSql: "COALESCE([RowDate], [SourceTime])",
                stored: false);

            migrationBuilder.Sql(CreateIndexSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: IndexName,
                schema: "calc",
                table: "CalcSubjectSourceRow");

            migrationBuilder.DropColumn(
                name: "AsOfTime",
                schema: "calc",
                table: "CalcSubjectSourceRow");
        }
    }
}
