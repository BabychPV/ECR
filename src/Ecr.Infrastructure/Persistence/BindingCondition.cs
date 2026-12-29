// src/Ecr.Infrastructure/Persistence/BindingCondition.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The condition of a binding (<c>cfg.CalculationBinding.MatchJson</c>) in SQL: which rows of the table show the result. The same rule as
/// <see cref="MethodologyRuleMatcher"/> has for the page and for the scripts, letter by letter: a server ignores blanks at the end of a text it compares,
/// so a sign follows on both sides, and a key is the number of a column as it is written, not one that can be read as it.
/// </summary>
/// <remarks>No braces in the statements: EF would take them for a parameter.</remarks>
internal static class BindingCondition
{
    /// <summary>A pair of a condition: the column and the text of its value.</summary>
    /// <param name="K">Id of the column, as it is written.</param>
    /// <param name="V">Text of the value.</param>
    internal readonly record struct Pair(string K, string? V);

    /// <summary>The pairs that a row has to meet; <c>null</c> - the condition holds for every row.</summary>
    /// <param name="matchJson">The condition; a broken one holds for no row. <c>null</c> - not known.</param>
    public static IReadOnlyList<Pair>? PairsOf(string? matchJson)
        => matchJson is null || CalculatedResultMatching.IsCatchAll(matchJson) ? null
            : MethodologyRuleMatcher.CanonicalPairs(matchJson) is { } pairs
                ? [.. pairs.Select(p => new Pair(p.Key, p.Value))]
                : [new Pair(string.Empty, null)];

    /// <summary><see cref="PairsOf"/> for <see cref="Holds"/>.</summary>
    /// <param name="matchJson">As in <see cref="PairsOf"/>.</param>
    public static string? Pairs(string? matchJson) => PairsOf(matchJson) is { } pairs ? JsonSerializer.Serialize(pairs) : null;

    /// <summary>The condition holds for a row, by the values the row has now. For rows of many documents.</summary>
    /// <param name="pairs">SQL of the pairs (<see cref="Pairs"/>); NULL holds for every row.</param>
    /// <param name="table">Table.</param>
    /// <param name="document">Document.</param>
    /// <param name="period">Month of the result.</param>
    /// <param name="copy">Copy of the sheet, 0 - the original.</param>
    /// <param name="rowKey">Key of the row.</param>
    /// <remarks>Every step is a seek by a key; the price is that of the pairs times the rows asked for.</remarks>
    public static string Holds(string pairs, string table, string document, string period, string copy, string rowKey) => $"""
        NOT EXISTS (SELECT 1 FROM OPENJSON({pairs}) WITH (K nvarchar(400), V nvarchar(4000)) AS cp
                     WHERE NOT EXISTS (
                       SELECT 1
                         FROM {Kept(table, document, period, copy)}
                        CROSS APPLY (SELECT 1 AS X WHERE {HasValue("ci.PeriodKey", "ci.Id", "cc.Id", "cp.V", rowKey)}) AS h))
        """;

    /// <summary>
    /// For the rows of one document and month: fills <c>@at</c> with the place of every pair, in the month and in each copy of the sheet, once.
    /// Then <see cref="Meets"/> asks a row. A pair without a place (no such column) holds for no row.
    /// </summary>
    /// <remarks>
    /// Parameters: <c>@conditions</c> (N - number of the condition, T - table, K and V - the pair), <c>@document</c>, <c>@periodKey</c>; the tables also
    /// come from <c>@cols (T)</c>: a result may have no table instance.
    /// </remarks>
    public static readonly string PlacesSql = $"""
        DECLARE @at TABLE (N int NOT NULL, Copy bigint NOT NULL, V nvarchar(4000) NULL, K int NULL, P int NULL, I bigint NULL);
        INSERT INTO @at (N, Copy, V, K, P, I)
        SELECT cp.N, s.Copy, cp.V, h.K, h.P, h.I
          FROM OPENJSON(@conditions) WITH (N int, T int, K nvarchar(400), V nvarchar(4000)) AS cp
          JOIN (SELECT o.TableDefId AS T, ISNULL(o.SheetCopyId, 0) AS Copy
                  FROM doc.TableInstance AS o
                 WHERE o.PeriodKey = @periodKey AND o.DocumentId = @document
                 UNION
                SELECT n.T, 0 FROM @cols AS n) AS s ON s.T = cp.T
         OUTER APPLY (SELECT cc.Id AS K, ci.PeriodKey AS P, ci.Id AS I FROM {Kept("cp.T", "@document", "@periodKey", "s.Copy")}) AS h
        OPTION (RECOMPILE, LOOP JOIN);
        """;

    /// <summary>The condition holds for a row, by the values it has now; asked of <c>@at</c> (<see cref="PlacesSql"/>).</summary>
    /// <param name="condition">SQL of the number of the condition; NULL holds for every row.</param>
    /// <param name="copy">Copy of the sheet, 0 - the original.</param>
    /// <param name="rowKey">Key of the row.</param>
    public static string Meets(string condition, string copy, string rowKey) => $"""
        NOT EXISTS (SELECT 1 FROM @at AS a
                     WHERE a.N = {condition} AND a.Copy = {copy} AND NOT {HasValue("a.P", "a.I", "a.K", "a.V", rowKey)})
        """;

    /// <summary>
    /// For <see cref="ChangedSince"/>: fills <c>@names</c> with the code that every column of <c>@at</c> has and those it had before the project renamed it,
    /// over any number of versions. Parameter: <c>@document</c>.
    /// </summary>
    /// <remarks>
    /// By code, because a version that keeps a code writes no rename. Two tables with the same codes are not told apart: a rename in one of them may count
    /// for the other, which is a mark too many and never one too few. Price: one read of the renames, two small tables, and a round per rename in a row.
    /// </remarks>
    public const string NamesSql = """
        DECLARE @renames TABLE (Was nvarchar(64) COLLATE DATABASE_DEFAULT NOT NULL, IsNow nvarchar(64) COLLATE DATABASE_DEFAULT NOT NULL,
                                PRIMARY KEY (IsNow, Was));
        INSERT INTO @renames (Was, IsNow)
        SELECT DISTINCT ro.Code, rn.Code
          FROM (SELECT rp.FromColumnDefId AS F, rp.ToColumnDefId AS T
                  FROM cfg.ColumnRenameProject AS rp
                 WHERE rp.ProjectId = (SELECT rd.ProjectId FROM doc.Document AS rd WHERE rd.Id = @document)
                 UNION
                SELECT rg.FromColumnDefId, rg.ToColumnDefId FROM cfg.ColumnRename AS rg WHERE rg.IsLegacyGlobal = 1) AS r
          JOIN cfg.ColumnDef AS ro ON ro.Id = r.F
          JOIN cfg.ColumnDef AS rn ON rn.Id = r.T
         WHERE ro.Code <> rn.Code;
        DECLARE @names TABLE (K int NOT NULL, Code nvarchar(64) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (K, Code));
        INSERT INTO @names (K, Code) SELECT DISTINCT na.K, nc.Code FROM @at AS na JOIN cfg.ColumnDef AS nc ON nc.Id = na.K;
        WHILE @@ROWCOUNT > 0
            INSERT INTO @names (K, Code)
            SELECT DISTINCT nn.K, nr.Was
              FROM @names AS nn
              JOIN @renames AS nr ON nr.IsNow = nn.Code
             WHERE NOT EXISTS (SELECT 1 FROM @names AS nk WHERE nk.K = nn.K AND nk.Code = nr.Was);
        """;

    /// <summary>A cell the condition is about was changed since <c>@since</c>, so today's values don't say which rows met it then.</summary>
    /// <remarks>
    /// One seek per row and pair, and only the partitions since then: a journal of the document may be long, a table is not. A move to another version leaves
    /// the entries under the column of the version it left: the second look, one more seek per row and pair, takes an entry of the row under a column of
    /// another table that has the code of the column or one that led to it (<see cref="NamesSql"/>, which stands before this).
    /// </remarks>
    public const string ChangedSince = """
        (EXISTS (SELECT 1
                  FROM doc.TableRow AS mr
                  JOIN aud.CellChange AS mc WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                    ON mc.DocumentId = @document AND mc.TableRowId = mr.Id AND mc.ColumnDefId = a.K AND mc.ChangedAt >= @since
                 WHERE mr.PeriodKey = a.P AND mr.TableInstanceId = a.I)
         OR EXISTS (SELECT 1
                      FROM doc.TableRow AS mr
                      JOIN aud.CellChange AS mc WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId)))
                        ON mc.DocumentId = @document AND mc.TableRowId = mr.Id AND mc.ColumnDefId <> a.K AND mc.ChangedAt >= @since
                      JOIN cfg.ColumnDef AS mo ON mo.Id = mc.ColumnDefId
                      JOIN cfg.ColumnDef AS mn ON mn.Id = a.K AND mn.TableDefId <> mo.TableDefId
                     WHERE mr.PeriodKey = a.P AND mr.TableInstanceId = a.I
                       AND EXISTS (SELECT 1 FROM @names AS mw WHERE mw.K = a.K AND mw.Code = mo.Code)))
        """;

    /// <summary>
    /// The column of the pair <c>cp</c> and the table instance that keeps its values: <c>FROM</c> and <c>WHERE</c>. In a table that is kept once a year a month
    /// column has its values in its own month and every other column in the first month of the year.
    /// </summary>
    private static string Kept(string table, string document, string period, string copy) => $"""
        cfg.ColumnDef AS cc WITH (FORCESEEK (PK_ColumnDef (Id)))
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
                          AND cc.Id = TRY_CAST(cp.K AS int) AND cp.K + N'|' = CONVERT(nvarchar(11), cc.Id) + N'|' AND cc.TableDefId = {table}
        """;

    /// <summary>The cell of a row has the text, as <see cref="MethodologyRuleMatcher.Text"/> writes it.</summary>
    private static string HasValue(string period, string instance, string column, string text, string rowKey) => $"""
        EXISTS (SELECT 1
                  FROM doc.TableRow AS cr1
                  JOIN doc.CellValue AS cl ON cl.PeriodKey = cr1.PeriodKey AND cl.TableRowId = cr1.Id AND cl.ColumnDefId = {column}
                 WHERE cr1.PeriodKey = {period} AND cr1.TableInstanceId = {instance} AND cr1.IsDeleted = 0
                   AND cr1.RowKey = {rowKey} COLLATE DATABASE_DEFAULT
                   AND COALESCE(cl.ValueString, CONVERT(nvarchar(60), cl.ValueNumeric), CONVERT(nvarchar(20), cl.ValueRegistryEntryId),
                                CASE cl.ValueBool WHEN 1 THEN N'True' WHEN 0 THEN N'False' END) COLLATE Latin1_General_BIN2 + N'|'
                       = {text} COLLATE Latin1_General_BIN2 + N'|')
        """;
}
