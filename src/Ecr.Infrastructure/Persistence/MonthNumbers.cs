// src/Ecr.Infrastructure/Persistence/MonthNumbers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-approved-month-later-input: the calculated numbers of a month that other months read, before and after a run that changed them, one record of
/// <c>aud.StructureChange</c> per column. The journal of cells has no numbers of methodologies and an old run is deleted, so nothing else can tell
/// an approved month that a number it was calculated from is another one now.
/// </summary>
/// <remarks>
/// A fingerprint and not the numbers: it is only compared, the first one after the approval with the last one (<see cref="ApprovedReadsMark"/>), so
/// numbers that came back leave no mark. Written only if another month reads the column and the year has an approved sheet.
/// </remarks>
internal static class MonthNumbers
{
    /// <summary><c>aud.StructureChange.Operation</c>; the entity type is <see cref="RecalculationSkips.AuditEntityType"/>.</summary>
    public const string Operation = "NumbersChanged";

    /// <summary>A column that shows results of a methodology.</summary>
    /// <param name="TableDefId">Table.</param>
    /// <param name="ColumnDefId">Column.</param>
    /// <param name="MethodologyId">Methodology.</param>
    /// <param name="OutputCode">Its output.</param>
    internal readonly record struct ResultColumn(int TableDefId, int ColumnDefId, int MethodologyId, string? OutputCode);

    /// <summary>A record: the numbers of a column in a month became other ones.</summary>
    internal sealed record Change(int PeriodKey, int ColumnDefId, DateTime At, long Id, string? Was, string? IsNow);

    private const string WriteSql = """
        WITH cols AS (
            SELECT DISTINCT C, M, O FROM OPENJSON(@columns) WITH (C int, M int, O nvarchar(200)))
        INSERT aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, OldJson, NewJson, ChangeReason,
                                    ChangedByUserId, CorrelationId)
        SELECT @now, @version, @entityType, k.C, @safe, @operation,
               N'{"numbers":"' + CONVERT(nvarchar(64), f.Was, 2) + N'"}', N'{"numbers":"' + CONVERT(nvarchar(64), f.IsNow, 2) + N'"}',
               N'recalc-numbers-read-by-other-month', @user, CONCAT(@head, @periodKey, N':', k.C)
          FROM (SELECT DISTINCT C FROM cols) AS k
         CROSS APPLY (
               SELECT HASHBYTES('SHA2_256', STRING_AGG(CASE WHEN n.IsNew = 0 THEN n.Line END, N';') WITHIN GROUP (ORDER BY n.Line)) AS Was,
                      HASHBYTES('SHA2_256', STRING_AGG(CASE WHEN n.IsNew = 1 THEN n.Line END, N';') WITHIN GROUP (ORDER BY n.Line)) AS IsNow
                 FROM (SELECT CASE WHEN r.CalculationRunId = @run THEN 1 ELSE 0 END AS IsNew,
                              CAST(CONCAT(r.TableInstanceId, N'|', r.SourceRowKey, N'|', r.OutputCode, N'|', r.Kind, N'|', r.SubstanceEntryId, N'|',
                                          r.UnitId, N'|', r.Value) AS nvarchar(max)) COLLATE Latin1_General_BIN2 AS Line
                         FROM calc.CalculationResult AS r
                         JOIN calc.MethodologyVersion AS v ON v.Id = r.MethodologyVersionId
                         JOIN cols AS c ON c.C = k.C AND c.M = v.MethodologyId AND (c.O IS NULL OR c.O = r.OutputCode)
                        WHERE r.PeriodKey = @periodKey AND r.DocumentId = @document
                          AND r.CalculationRunId IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON(@runs) AS j)) AS n) AS f
         WHERE ISNULL(f.Was, 0x) <> ISNULL(f.IsNow, 0x)
           AND EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                        WHERE a.DocumentId = @document AND a.Status = @approved AND a.PeriodKey BETWEEN @year * 100 + 1 AND @year * 100 + 99);
        """;

    /// <summary>The beginning of <c>CorrelationId</c> of the records of a document.</summary>
    /// <param name="documentId">Document.</param>
    public static string Head(long documentId)
        => string.Create(CultureInfo.InvariantCulture, $"{RecalculationSkips.AuditCorrelationPrefix}{documentId}:numbers:");

    /// <summary>Records what a run changed; call it in the transaction that makes the run current, before it does.</summary>
    /// <param name="db">Context.</param>
    /// <param name="now">Moment of the record.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="templateVersionId">Template version of the document.</param>
    /// <param name="periodKey">Month of the run.</param>
    /// <param name="runId">The run.</param>
    /// <param name="userId">Who started it; <c>null</c> - nobody.</param>
    /// <param name="columns">Columns that show changed results.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task WriteAsync(
        EcrDbContext db, DateTime now, long documentId, int templateVersionId, int periodKey, long runId, int? userId,
        IReadOnlyCollection<ResultColumn> columns, CancellationToken ct)
    {
        if (columns.Count == 0)
        {
            return;
        }

        var current = CurrentRunSelection
            .Effective(await CurrentRunSelection.RunsOfDocumentAsync(db, documentId, ct).ConfigureAwait(false), documentId, periodKey)
            .Select(r => r.Id)
            .Where(id => id != runId);
        object[] parameters =
        [
            new SqlParameter("@columns", JsonSerializer.Serialize(columns.Select(c => new { C = c.ColumnDefId, M = c.MethodologyId, O = c.OutputCode }))),
            new SqlParameter("@now", System.Data.SqlDbType.DateTime2) { Value = now },
            new SqlParameter("@version", templateVersionId),
            new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
            new SqlParameter("@safe", (byte)ChangeClass.Safe),
            new SqlParameter("@operation", Operation),
            new SqlParameter("@user", userId ?? 0),
            new SqlParameter("@head", Head(documentId)),
            new SqlParameter("@periodKey", periodKey),
            new SqlParameter("@year", periodKey / 100),
            new SqlParameter("@document", documentId),
            new SqlParameter("@run", runId),
            new SqlParameter("@runs", JsonSerializer.Serialize(current.Append(runId))),
            new SqlParameter("@approved", (byte)DocumentStatus.Approved),
        ];
        await db.Database.ExecuteSqlRawAsync(EscapedWriteSql, parameters, ct).ConfigureAwait(false);
    }

    /// <summary>EF reads a brace in a raw statement as a place for a parameter.</summary>
    private static readonly string EscapedWriteSql =
        WriteSql.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);

    /// <summary>The records in the order they were written.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="records">Rows of the journal.</param>
    public static List<Change> Parse(long documentId, IEnumerable<ApprovedReadsMark.Recorded> records)
    {
        var head = Head(documentId).Length;
        return
        [
            .. records
                .Select(r => (Record: r, Key: r.CorrelationId[head..].Split(':')))
                .Select(r => new Change(
                    int.Parse(r.Key[0], CultureInfo.InvariantCulture), int.Parse(r.Key[1], CultureInfo.InvariantCulture),
                    r.Record.At, r.Record.Id, r.Record.Was, r.Record.IsNow))
                .OrderBy(c => c.At)
                .ThenBy(c => c.Id),
        ];
    }

    /// <summary>The columns whose numbers are not the ones they were at a moment, each with its first change since.</summary>
    /// <param name="changes">Records in the order they were written.</param>
    /// <param name="since">The moment.</param>
    public static List<Change> Differ(List<Change> changes, DateTime since)
        =>
        [
            .. changes
                .Where(c => c.At > since)
                .GroupBy(c => (c.PeriodKey, c.ColumnDefId))
                .Where(g => !string.Equals(g.First().Was, g.Last().IsNow, StringComparison.Ordinal))
                .Select(g => g.First()),
        ];
}
