using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// <c>UQ_RegistryValue</c> покриває рядок <c>dic.RegistryValue</c>: ключ той самий (<c>RegistryEntryId</c>,
    /// <c>RegistryFieldDefId</c>), у <c>INCLUDE</c> — колонки значень, автор і колонки періоду.
    /// </summary>
    /// <remarks>
    /// CALC-ENGINE-PERF (крок 6 відкладав це як зміну схеми; runbook, опис <c>UQ_RegistryValue</c>). Знімок довідників
    /// перерахунку (<c>FOR SYSTEM_TIME AS OF</c>) і <c>ListValuesForEntriesAsync</c> брали тут лише ключ: малий довідник —
    /// seek + дочитування з кластерного (key lookup), великий — повне сканування кластерного. Копія Land, 97 387 значень:
    /// знімок довідника на 895 записів 1358 → 85 логічних читань, читання значень 20 записів (сутність EF) 422 → 81.
    /// <para>
    /// ⛔ Сирим SQL, а не <c>DropIndex</c> + <c>CreateIndex</c>, з тієї ж причини, що й <c>RV01_ValueRefIndex</c>:
    /// <c>DROP_EXISTING</c> — без проміжку, коли унікальність не перевіряється; <c>ONLINE = ON</c> там, де він є; перевірка
    /// форми (індекс, уже перебудований DBA, не перебудовується вдруге). Модель, Designer і знімок — як згенерував EF.
    /// </para>
    /// </remarks>
    public partial class RV02_RegistryValueCovering : Migration
    {
        /// <summary>Колонка-ознака покривної форми: без неї індекс — стара форма з двох ключових колонок.</summary>
        private const string MarkerColumn = "PeriodEnd";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CoveringIndexSql(D450DocumentOwnerIndex.EngineEditionExpression));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(KeyOnlyIndexSql(D450DocumentOwnerIndex.EngineEditionExpression));
        }

        /// <summary>T-SQL покривної форми для заданої редакції (літерал — у тесті гілки без ONLINE).</summary>
        /// <param name="engineEdition">Вираз T-SQL типу <c>int</c>; див. <see cref="D450DocumentOwnerIndex.EngineEditionExpression"/>.</param>
        /// <returns>Текст T-SQL; повторне виконання нічого не змінює.</returns>
        public static string CoveringIndexSql(string engineEdition)
            => Rebuild(
                engineEdition,
                // ⚠ Літералом, а не з конфігурації: міграція — знімок схеми на свою дату, пізніша зміна моделі її не міняє.
                "INCLUDE (ValueNumeric, ValueString, ValueDate, ValueBool, ValueRefEntryId, ValueUnitId, ChangedByUserId, "
                + "PeriodStart, PeriodEnd) ",
                whenCovering: false);

        /// <summary>T-SQL ключової форми (відкат): лише <c>RegistryEntryId</c>, <c>RegistryFieldDefId</c>.</summary>
        /// <param name="engineEdition">Вираз T-SQL типу <c>int</c>.</param>
        /// <returns>Текст T-SQL; повторне виконання нічого не змінює.</returns>
        public static string KeyOnlyIndexSql(string engineEdition)
            => Rebuild(engineEdition, string.Empty, whenCovering: true);

        /// <summary>Перебудова <c>UQ_RegistryValue</c> у задану форму, лише якщо індекс зараз у протилежній.</summary>
        private static string Rebuild(string engineEdition, string include, bool whenCovering)
            => $"""
                DECLARE @rv02Edition int = {engineEdition};
                DECLARE @rv02With nvarchar(80) =
                    CASE WHEN @rv02Edition IN (3, 5, 8) THEN N'WITH (DROP_EXISTING = ON, ONLINE = ON)'
                         ELSE N'WITH (DROP_EXISTING = ON)' END;
                DECLARE @rv02Covering bit = CASE WHEN EXISTS (
                    SELECT 1
                      FROM sys.indexes AS i
                      JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                      JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                     WHERE i.object_id = OBJECT_ID(N'dic.RegistryValue') AND i.name = N'UQ_RegistryValue'
                       AND ic.is_included_column = 1 AND c.name = N'{MarkerColumn}') THEN 1 ELSE 0 END;
                DECLARE @rv02 nvarchar(max) =
                      N'CREATE UNIQUE NONCLUSTERED INDEX UQ_RegistryValue ON dic.RegistryValue (RegistryEntryId, RegistryFieldDefId) '
                    + N'{include}'
                    + @rv02With
                    + N';';

                IF INDEXPROPERTY(OBJECT_ID(N'dic.RegistryValue'), N'UQ_RegistryValue', 'IndexID') IS NOT NULL
                   AND @rv02Covering = {(whenCovering ? 1 : 0)}
                    EXEC sys.sp_executesql @rv02;
                """;
    }
}
