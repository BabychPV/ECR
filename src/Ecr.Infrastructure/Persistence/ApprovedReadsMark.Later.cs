// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Later.cs
using System.Globalization;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Scripting;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// fx-approved-month-later-input: which later months an approved sheet may read. An earlier month is taken for read whenever a script reads "another
/// month"; a later one is typed in while the approved month rests, so there the script must be able to name it, or every approved month would be
/// marked by ordinary work.
/// </content>
internal static partial class ApprovedReadsMark
{
    /// <summary>Libraries deeper than this are not opened: the script counts as reading any month.</summary>
    private const int MaxImportDepth = 8;

    /// <summary>A version of a methodology of the sheet, or of a library it imports.</summary>
    internal sealed record ScriptOf(int MethodologyId, int Depth, string? ScriptText, byte NumericMode, bool IsLibrary);

    /// <summary>
    /// The later months (bit m for month m) in which a change of a column may reach the sheet. Column 0 stands for "some column of the month": a
    /// month with more records than were looked at.
    /// </summary>
    /// <remarks>
    /// The months are known for what the sheet reads itself. On the way there (an input, a number made from it, the number the sheet reads) only
    /// the columns are known: an input of March that belongs to the methodology of February's number marks January too. A mark too many.
    /// </remarks>
    private static async Task<int> LaterAsync(
        EcrDbContext db, ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, Target target, int columnId,
        CancellationToken ct)
    {
        var month = new PeriodKey(target.PeriodKey).Sequence;
        version.Indexes ??= await IndexesAsync(db, [.. version.Bound.Select(b => b.MethodologyId).Distinct()], ct).ConfigureAwait(false);
        if (columnId != 0)
        {
            // The records of a month column are in its own month, those of a common column in the first one: that is never a later month.
            var column = version.Columns.Find(c => c.Id == columnId);
            return column is { IsMonthColumn: true, MonthNumber: { } of } && of > month
                   && await ReadsLaterAsync(runtime, edges, version, target.SheetDefId, month, [columnId], ct).ConfigureAwait(false)
                ? 1 << of
                : 0;
        }

        var later = 0;
        for (var m = month + 1; m <= 12; m++)
        {
            var columns = version.Columns.Where(c => c.IsMonthColumn && c.MonthNumber == m).Select(c => c.Id).ToHashSet();
            if (await ReadsLaterAsync(runtime, edges, version, target.SheetDefId, month, columns, ct).ConfigureAwait(false))
            {
                later |= 1 << m;
            }
        }

        return later;
    }

    private static async Task<bool> ReadsLaterAsync(
        ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, int sheetDefId, int month, HashSet<int> changed,
        CancellationToken ct)
    {
        if (await ReachAsync(runtime, edges, version, changed, ct).ConfigureAwait(false) is not { } reach)
        {
            return false;
        }

        var sheetTables = version.Tables.Where(t => t.SheetDefId == sheetDefId).Select(t => t.Id).ToHashSet();
        return version.Bound
            .Where(b => sheetTables.Contains(b.TableDefId))
            .Any(b => WorksIn(version, b, month)
                      && reach.Columns.Exists(c => c.IsMonthColumn && c.MonthNumber > month
                                                && (reach.Readers.Contains(b.MethodologyId)
                                                    || (c.TableDefId == b.TableDefId && version.Fields.TryGetValue(b.MethodologyId, out var fields)
                                                        && fields.ReadsForeign(c, version.Names[c.Id])))
                                                && MayRead(version, b.MethodologyId, c, month)));
    }

    /// <summary>A methodology that fills a column of one month is calculated in that month only.</summary>
    private static bool WorksIn(VersionReads version, RecalculationJob.OwnerReaderBinding binding, int month)
        => version.FilledBy(binding) is not { } filled || MonthColumnReads.MonthOf(filled) is not { } works || works == month;

    private static bool MayRead(VersionReads version, int methodologyId, ColumnDef column, int month)
    {
        if (!version.Indexes!.TryGetValue(methodologyId, out var indexes))
        {
            return false; // Not a script: it takes the values of its own month.
        }

        // By its code a column is the same number in every month.
        return indexes is null
               || indexes.ContainsKey(column.Code)
               || version.Names[column.Id].Any(n => indexes.TryGetValue(n, out var read) && read.MayRead(column.MonthNumber!.Value, month));
    }

    /// <summary>The month indexes of the scripts, their libraries included; <c>null</c> - a script that cannot be read to its end.</summary>
    private static async Task<Dictionary<int, Dictionary<string, MonthIndexes>?>> IndexesAsync(
        EcrDbContext db, int[] methodologyIds, CancellationToken ct)
    {
        if (methodologyIds.Length == 0)
        {
            return [];
        }

        var ids = string.Join(',', methodologyIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        var used = $"IN ({(byte)TemplateVersionStatus.Published}, {(byte)TemplateVersionStatus.Deprecated})";
        var sql = $"""
            WITH scripts AS (
                SELECT v.MethodologyId AS Root, v.Id, 0 AS Depth
                  FROM calc.MethodologyVersion AS v
                 WHERE v.MethodologyId IN ({ids}) AND v.Status {used} AND v.Engine = {(byte)MethodologyEngine.Script}
                UNION ALL
                SELECT s.Root, l.Id, s.Depth + 1
                  FROM scripts AS s
                  JOIN calc.MethodologyImport AS i ON i.MethodologyVersionId = s.Id
                  JOIN calc.MethodologyVersion AS l ON l.MethodologyId = i.ImportedMethodologyId AND l.Status {used}
                 WHERE s.Depth < {MaxImportDepth})
            SELECT d.Root AS MethodologyId, d.Depth, v.ScriptText, CAST(v.NumericMode AS tinyint) AS NumericMode,
                   CAST(CASE WHEN m.Kind = {(byte)MethodologyKind.Library} THEN 1 ELSE 0 END AS bit) AS IsLibrary
              FROM (SELECT Root, Id, MAX(Depth) AS Depth FROM scripts GROUP BY Root, Id) AS d
              JOIN calc.MethodologyVersion AS v ON v.Id = d.Id
              JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
            """;
        var scripts = await db.Database.SqlQueryRaw<ScriptOf>(sql).ToListAsync(ct).ConfigureAwait(false);
        return scripts.GroupBy(s => s.MethodologyId).ToDictionary(g => g.Key, g => Together(g));
    }

    private static readonly MonthIndexes OwnMonth = new(new HashSet<int>(), new HashSet<int> { 0 }, Unknown: false);

    private static Dictionary<string, MonthIndexes>? Together(IEnumerable<ScriptOf> scripts)
    {
        var all = new Dictionary<string, MonthIndexes>(StringComparer.OrdinalIgnoreCase);
        foreach (var script in scripts)
        {
            var compiled = ScriptCompiler
                .Compile(script.ScriptText ?? string.Empty, new ScriptCompileOptions((NumericMode)script.NumericMode, script.IsLibrary))
                .Script;
            if (script.Depth >= MaxImportDepth || compiled is null || ScriptMonthIndexes.Of(compiled) is not { } indexes)
            {
                return null;
            }

            // A column named without a month: by the name of a month column it is the one of the month itself.
            foreach (var plain in compiled.RowFields.Concat(compiled.TableColumns.Values.SelectMany(c => c)).Where(f => !f.IsMonthly))
            {
                all.TryAdd(plain.Name, OwnMonth);
            }

            foreach (var (column, read) in indexes)
            {
                all[column] = all.TryGetValue(column, out var before)
                    ? new MonthIndexes(
                        before.Months.Union(read.Months).ToHashSet(), before.Offsets.Union(read.Offsets).ToHashSet(), before.Unknown || read.Unknown)
                    : read;
            }
        }

        return all;
    }
}
