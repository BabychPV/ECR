// tests/Ecr.Infrastructure.Tests/Persistence/TwoRulesOfTypedNumbersTests.OtherReaders.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Integration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <content>
/// The four that ask "is it the number of a person" and set no mark: the load of the source (<c>IntegrationCellPatcher</c>), the inspector of a cell
/// (<c>CellSourceStore</c>), the preview of a move (<c>TypedNumbersInDoubtSql</c>) and the look at numbers typed while a binding was made
/// (<c>TypedMeanwhileSql</c>).
/// </content>
public sealed partial class TwoRulesOfTypedNumbersTests
{
    private sealed record Asked(
        EcrDbContext Db, TestDocument Doc, List<(int Period, long Instance, IReadOnlyList<long> Rows)> Months, int[] Bound, int[] Former,
        List<(int BindingId, int ColumnDefId, string RowKey)> Cells);

    /// <summary>
    /// Every difference from the marks is named here and is meant: no writer leaves a typed entry last on a calculated number, a row that is deleted takes
    /// no number and is shown nowhere, and the last two are not asked about a cell that has its mark. The look at a new binding is short: the
    /// column has the id of today.
    /// </summary>
    private async Task AssertOtherReadersAsync(Asked asked, bool onceAYear, List<(string Case, int Column, int Period)> marked)
    {
        string[] lenient = ["calculated", "deleted row"];
        if (onceAYear)
        {
            // The mark of a year is set in the month that keeps the number; these two say only whose number it is. A cell with a mark is no question there.
            string[] left = [.. lenient, "has a mark"];
            var kept = Text(marked.Where(m => !left.Contains(m.Case)).Select(m => (m.Case, m.Column, 0)));
            Assert.Equal(kept, Text((await HeldByTheLoadAsync(asked, routed: true)).Where(m => !left.Contains(m.Case))));
            Assert.Equal(kept, Text((await TypedByTheInspectorAsync(asked, onceAYear: true)).Where(m => !left.Contains(m.Case))));
            return;
        }

        var column = asked.Bound[0];
        var all = lenient.SelectMany(c => asked.Months.Select(m => (c, column, m.Period))).ToList();
        Assert.Equal(Text(marked.Concat(all)), Text(await HeldByTheLoadAsync(asked, routed: false)));
        Assert.Equal(Text(marked.Concat(all)), Text(await TypedByTheInspectorAsync(asked, onceAYear: false)));

        var cases = marked.Select(m => m.Case).Distinct().Except(["has a mark"]).ToList();
        Assert.Equal(
            cases.Except(["typed on the former version"]).Concat(lenient).Order(StringComparer.Ordinal), (await TypedMeanwhileAsync(asked)).Order(StringComparer.Ordinal));
        Assert.Equal(cases.Append("calculated").Order(StringComparer.Ordinal), (await NamedByTheMoveAsync(asked)).Order(StringComparer.Ordinal));
    }

    private static List<string> Text(IEnumerable<(string Case, int Column, int Period)> cells)
        => [.. cells.Select(c => $"{c.Case} | {c.Column} | {c.Period}").Distinct().Order(StringComparer.Ordinal)];

    private async Task<List<(string Case, int Column, int Period)>> HeldByTheLoadAsync(Asked asked, bool routed)
    {
        var codes = await asked.Db.ColumnDefs.AsNoTracking().Where(c => asked.Bound.Contains(c.Id)).ToDictionaryAsync(c => c.Code, c => c.Id);
        var held = new List<(string, int, int)>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var month in asked.Months)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = routed ? IntegrationCellPatcher.ManualCellsRoutedSql : IntegrationCellPatcher.ManualCellsSql;
            command.Parameters.Add("@document", SqlDbType.BigInt).Value = asked.Doc.DocumentId;
            command.Parameters.Add("@period", SqlDbType.Int).Value = month.Period;
            command.Parameters.Add("@renamed", SqlDbType.NVarChar, -1).Value = "[]";
            if (routed)
            {
                command.Parameters.Add("@table", SqlDbType.Int).Value = asked.Doc.TableDefId;
                command.Parameters.Add("@yearFrom", SqlDbType.Int).Value = 202601;
                command.Parameters.Add("@yearTo", SqlDbType.Int).Value = 202699;
            }
            else
            {
                command.Parameters.Add("@instance", SqlDbType.BigInt).Value = month.Instance;
            }

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (reader.GetBoolean(2) && codes.TryGetValue(reader.GetString(1), out var column))
                {
                    held.Add((CaseOf(asked, reader.GetString(0)), column, routed ? 0 : month.Period));
                }
            }
        }

        return held;
    }

    private static async Task<List<(string Case, int Column, int Period)>> TypedByTheInspectorAsync(Asked asked, bool onceAYear)
    {
        var store = new CellSourceStore(asked.Db, Substitute.For<IUnitCatalog>());
        var typed = new List<(string, int, int)>();
        foreach (var (_, column, rowKey) in asked.Cells)
        {
            // The month that keeps the number is the last one asked about.
            int[][] questions = !onceAYear ? [.. asked.Months.Select(m => new[] { m.Period })]
                : column == asked.Bound[0] ? [[202603, 202605, 202601]]
                : [[202603]];
            foreach (var months in questions)
            {
                var last = await store.LastWriteAsync(asked.Doc.DocumentId, asked.Doc.TableDefId, rowKey, column, months, CancellationToken.None);
                if (last is not null && CellChangeOrigins.IsHuman(last.Origin) && !string.IsNullOrEmpty(last.NewValue))
                {
                    typed.Add((CaseOf(asked, rowKey), column, onceAYear ? 0 : months[^1]));
                }
            }
        }

        return typed;
    }

    private static async Task<List<string>> TypedMeanwhileAsync(Asked asked)
    {
        var bindings = JsonSerializer.Serialize(asked.Cells.Select(c => new
        {
            b = c.BindingId, c = c.ColumnDefId, r = c.RowKey, f = "2026-11-01T00:00:00.000", u = "2026-11-30T00:00:00.000",
        }));
        var found = await asked.Db.Database.SqlQueryRaw<int>(
                MaterializeCollectedDataJob.TypedMeanwhileSql,
                new SqlParameter("@bindings", SqlDbType.NVarChar, -1) { Value = bindings },
                new SqlParameter("@project", SqlDbType.Int) { Value = asked.Doc.ProjectId },
                new SqlParameter("@from", SqlDbType.Int) { Value = 202601 },
                new SqlParameter("@to", SqlDbType.Int) { Value = 202612 })
            .ToListAsync();
        return [.. asked.Cells.Where(c => found.Contains(c.BindingId)).Select(c => CaseOf(asked, c.RowKey))];
    }

    /// <summary>It names only what no mark can keep, so every month is approved first. The answer is a number for each column: one cell is asked at a time.</summary>
    private static async Task<List<string>> NamedByTheMoveAsync(Asked asked)
    {
        foreach (var month in asked.Months)
        {
            await asked.Db.Database.ExecuteSqlAsync(
                $"INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status) VALUES ({asked.Doc.DocumentId}, {asked.Doc.SheetDefId}, {month.Period}, 2)");
        }

        var named = new List<string>();
        foreach (var (_, column, rowKey) in asked.Cells)
        {
            var numbers = await new DocumentVersionMigrationStore(asked.Db).CountTypedNumbersInDoubtAsync(
                asked.Doc.ProjectId, 0,
                [new TypedNumberEntry(column, column, column, InDoubt: false), new TypedNumberEntry(asked.Former[0], column, column, InDoubt: false)],
                [new NewlyBoundCell(column, rowKey, Month: null)], yearTarget: false, CancellationToken.None);
            if (numbers.GetValueOrDefault(column) is var count and not 0)
            {
                Assert.True(count == asked.Months.Count, $"{CaseOf(asked, rowKey)}: {count.ToString(CultureInfo.InvariantCulture)}");
                named.Add(CaseOf(asked, rowKey));
            }
        }

        return named;
    }

    private static string CaseOf(Asked asked, string rowKey) => Cases[asked.Cells.FindIndex(c => c.RowKey == rowKey)];
}
