// src/Ecr.Infrastructure/Persistence/BindingCondition.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The condition of a binding (<c>cfg.CalculationBinding.MatchJson</c>) in SQL: which rows of the table show the result. The same rule as
/// <see cref="MethodologyRuleMatcher"/> has for the page and for the scripts.
/// </summary>
internal static class BindingCondition
{
    /// <summary>The pairs for <see cref="Holds"/>; <c>null</c> - the condition holds for every row.</summary>
    /// <param name="matchJson">The condition; a broken one holds for no row. <c>null</c> - not known.</param>
    public static string? Pairs(string? matchJson)
        => matchJson is null || CalculatedResultMatching.IsCatchAll(matchJson) ? null
            : MethodologyRuleMatcher.CanonicalPairs(matchJson) is { } pairs
                ? JsonSerializer.Serialize(pairs.Select(p => new { K = p.Key, V = p.Value }))
                : JsonSerializer.Serialize(new[] { new { K = string.Empty, V = (string?)null } });

    /// <summary>The condition holds for a row, by the values the row has now.</summary>
    /// <param name="pairs">SQL of the pairs (<see cref="Pairs"/>); NULL holds for every row.</param>
    /// <param name="table">Table.</param>
    /// <param name="document">Document.</param>
    /// <param name="period">Month of the result.</param>
    /// <param name="copy">Copy of the sheet, 0 - the original.</param>
    /// <param name="rowKey">Key of the row.</param>
    /// <remarks>
    /// In a table that is kept once a year a month column has its values in its own month and every other column in the first month of the year. Every
    /// step is a seek by a key; the price is that of the pairs times the rows asked for. No braces: EF would take them for a parameter.
    /// </remarks>
    public static string Holds(string pairs, string table, string document, string period, string copy, string rowKey) => $"""
        NOT EXISTS (SELECT 1 FROM OPENJSON({pairs}) WITH (K nvarchar(400), V nvarchar(4000)) AS cp
                     WHERE NOT EXISTS (
                       SELECT 1
                         FROM cfg.ColumnDef AS cc
                         JOIN cfg.TableDef AS ct ON ct.Id = cc.TableDefId
                         JOIN cfg.SheetDef AS cs ON cs.Id = ct.SheetDefId
                         JOIN cfg.TemplateVersion AS cv ON cv.Id = cs.TemplateVersionId
                         JOIN doc.TableInstance AS ci
                           ON ci.DocumentId = {document} AND ci.TableDefId = ct.Id AND ISNULL(ci.SheetCopyId, 0) = {copy}
                          AND ci.PeriodKey = CASE WHEN cv.Layout <> 1 OR {copy} <> 0 OR ct.LayoutKind NOT IN (0, 3) THEN {period}
                                                  WHEN cc.IsMonthColumn = 1 THEN {period} / 100 * 100 + cc.MonthNumber
                                                  ELSE (SELECT MIN(cm.PeriodKey)
                                                          FROM doc.Document AS cd
                                                          JOIN doc.Period AS cm ON cm.ProjectId = cd.ProjectId
                                                           AND cm.PeriodKey BETWEEN {period} / 100 * 100 + 1 AND {period} / 100 * 100 + 99
                                                         WHERE cd.Id = {document}) END
                         JOIN doc.TableRow AS cr1
                           ON cr1.PeriodKey = ci.PeriodKey AND cr1.TableInstanceId = ci.Id AND cr1.IsDeleted = 0
                          AND cr1.RowKey = {rowKey} COLLATE DATABASE_DEFAULT
                         JOIN doc.CellValue AS cl ON cl.PeriodKey = cr1.PeriodKey AND cl.TableRowId = cr1.Id AND cl.ColumnDefId = cc.Id
                        WHERE cc.Id = TRY_CAST(cp.K AS int) AND cc.TableDefId = {table}
                          AND COALESCE(cl.ValueString, CONVERT(nvarchar(60), cl.ValueNumeric), CONVERT(nvarchar(20), cl.ValueRegistryEntryId),
                                       CASE cl.ValueBool WHEN 1 THEN N'True' WHEN 0 THEN N'False' END) COLLATE Latin1_General_BIN2
                              = cp.V COLLATE Latin1_General_BIN2))
        """;
}
