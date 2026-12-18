// src/Ecr.Infrastructure/Persistence/TemplateVersionStore.CellBindings.cs
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-603: прив'язки комірок до PI (<c>ext.CellSourceBinding</c>) при клоні версії шаблону.</summary>
public sealed partial class TemplateVersionStore
{
    /// <summary>
    /// Копіює ЧИННІ прив'язки комірок до PI версії-джерела на таблиці й колонки клону — ОДНИМ <c>INSERT … SELECT</c>
    /// (без звернень на кожну прив'язку). Відповідник шукається за кодами аркуш/таблиця/колонка — тією самою
    /// ідентичністю, що й гранти, <c>cfg.CalculationBinding</c> і <c>cfg.MonthInputAlias</c>; рядок — той самий
    /// <c>RowKey</c>; мапінг-якір збору (<c>EntityFieldMapId</c>), вікно, згортка й прапори — без змін.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠ Прив'язки посилаються на <c>TableDefId</c>/<c>ColumnDefId</c> КОНКРЕТНОЇ версії, а синк бере лише прив'язки
    /// таблиці екземпляра (<c>MaterializeCollectedDataJob.CellBindings</c>). Без копії документи, перенесені на
    /// опубліковану нову версію, тихо переставали б отримувати значення PI.
    /// </para>
    /// <para>
    /// ⛔ Не копіюється (так само, як <c>CloneCalculationBindingsAsync</c>/<c>CloneMonthInputAliasesAsync</c> пропускають
    /// видалену ціль): знята прив'язка (<c>IsActive = 0</c> — лишається історією значень джерела); прив'язка, чий
    /// аркуш, таблиця чи колонка в клоні видалені або колонка обчислювана (<c>DataType</c> Formula = 6 /
    /// Calculated = 8 — у неї значення PI не пишеться, <c>CellBindingSupport.RequireBindableColumn</c>); прив'язка,
    /// рядка якої (<c>cfg.RowDef</c> за <c>RowKey</c>, не видалений) у таблиці клону немає. Коди унікальні в межах
    /// батька разом із видаленими (<c>UQ_SheetDef</c>/<c>UQ_TableDef</c>/<c>UQ_ColumnDef</c>), тож відповідність
    /// однозначна, і <c>UQ_CellSourceBinding_Cell</c> (одна чинна на комірку) не порушиться.
    /// </para>
    /// <para>
    /// ⚠ Копія — НОВИЙ рядок клону: автор і час — того, хто клонує (як у самої версії), а не автора прив'язки-джерела.
    /// Значень (<c>ext.CellSourceValue</c>) копія не має: їх заповнить синк для документів на новій версії.
    /// </para>
    /// <para>
    /// ⚠ Кличеться ПІСЛЯ збереження клону (потрібні Id його структури), у тій самій транзакції клону.
    /// </para>
    /// </remarks>
    /// <param name="cloneId">Клон.</param>
    /// <param name="sourceVersionId">Версія-джерело.</param>
    /// <param name="userId">Хто клонує.</param>
    /// <param name="utcNow">Коли (UTC, з <c>IClock</c> обробника).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки прив'язок скопійовано.</returns>
    private Task<int> CopyCellBindingsAsync(int cloneId, int sourceVersionId, int userId, DateTime utcNow, CancellationToken ct)
        => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO ext.CellSourceBinding
                (EntityFieldMapId, TableDefId, ColumnDefId, RowKey, Aggregation, IsStep, WindowKind,
                 StartMonthOffset, StartDay, StartHour, EndMonthOffset, EndDay, EndHour,
                 AllowManualOverride, IsActive, CreatedByUserId, CreatedAt, ModifiedAt)
            SELECT b.EntityFieldMapId, nt.Id, nc.Id, b.RowKey, b.Aggregation, b.IsStep, b.WindowKind,
                   b.StartMonthOffset, b.StartDay, b.StartHour, b.EndMonthOffset, b.EndDay, b.EndHour,
                   b.AllowManualOverride, CAST(1 AS bit), {userId}, {utcNow}, {utcNow}
              FROM ext.CellSourceBinding AS b
              JOIN cfg.TableDef AS ot ON ot.Id = b.TableDefId
              JOIN cfg.SheetDef AS os ON os.Id = ot.SheetDefId AND os.TemplateVersionId = {sourceVersionId}
              JOIN cfg.ColumnDef AS oc ON oc.Id = b.ColumnDefId
              JOIN cfg.SheetDef AS ns ON ns.TemplateVersionId = {cloneId} AND ns.Code = os.Code AND ns.IsDeleted = 0
              JOIN cfg.TableDef AS nt ON nt.SheetDefId = ns.Id AND nt.Code = ot.Code AND nt.IsDeleted = 0
              JOIN cfg.ColumnDef AS nc ON nc.TableDefId = nt.Id AND nc.Code = oc.Code AND nc.IsDeleted = 0
                                      AND nc.DataType NOT IN (6, 8)
             WHERE b.IsActive = 1
               AND EXISTS (SELECT 1 FROM cfg.RowDef AS nr
                            WHERE nr.TableDefId = nt.Id AND nr.RowKey = b.RowKey AND nr.IsDeleted = 0);
            """,
            ct);
}
