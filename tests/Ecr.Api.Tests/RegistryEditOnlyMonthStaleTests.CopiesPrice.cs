// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.CopiesPrice.cs
using System.Collections.Concurrent;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F94: what the copies that read an edited sheet add to the job of the edit.</summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <summary>A copy whose number changes may cost its own write; the READS are the same with ten copies as with one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-copy-reads-edited-sheet")]
    public async Task Ten_copies_that_read_an_edited_sheet_cost_no_more_reads_than_one()
    {
        var none = await CommandsOfEditAsync(copies: 0).ConfigureAwait(true);
        var one = await CommandsOfEditAsync(copies: 1).ConfigureAwait(true);
        var ten = await CommandsOfEditAsync(copies: 10).ConfigureAwait(true);

        var more = ten.Reads.Where(r => r.Value > one.Reads.GetValueOrDefault(r.Key)).Select(r => $"{one.Reads.GetValueOrDefault(r.Key)} -> {r.Value}: {r.Key}");
        Assert.True(
            ten.Reads.Values.Sum() <= one.Reads.Values.Sum(),
            $"commands with 0, 1, 10 copies: {none.Total}, {one.Total}, {ten.Total}; reads: {none.Reads.Values.Sum()}, {one.Reads.Values.Sum()}, {ten.Reads.Values.Sum()}\n"
            + string.Join('\n', more));
    }

    private async Task<(int Total, Dictionary<string, int> Reads)> CommandsOfEditAsync(int copies)
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(false);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(false);
        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5)) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(false);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(false);
        var rows = new List<Reader>();
        for (var i = 0; i < copies; i++)
        {
            rows.Add(b with { RowId = (await AddCopyAsync(s, b.SheetDefId, b.TableDefId, "B1", (short)(i + 2)).ConfigureAwait(false)).RowId });
        }

        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(false);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(false);

        // The value is stored and its job run here, in this flow of execution: only its commands are counted.
        long row;
        await using (var db = s.Builder.CreateContext())
        {
            var column = s.Document.ColumnDefIds[1];
            row = await StoreAsync(db, s, column).ConfigureAwait(false);
        }

        var payload = JsonSerializer.Serialize(
            new FormulaRecalculationRequest(s.Document.TableInstanceId, s.PeriodKey, [new DirtyCell(row, s.Document.ColumnDefIds[1])], s.Document.DocumentId));
        var texts = new ConcurrentQueue<string>();
        var measuring = new AsyncLocal<bool>();
        using (var counter = new SqlClientCommandCounter(new CommandTally(), command =>
               {
                   if (!measuring.Value)
                   {
                       return false;
                   }

                   texts.Enqueue(command.CommandText ?? string.Empty);
                   return true;
               }))
        {
            using var scope = app.Services.CreateScope();
            var job = scope.ServiceProvider.GetRequiredService<IFormulaRecalculationJob>();
            measuring.Value = true;
            await job.ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(false);
            measuring.Value = false;
        }

        foreach (var copy in rows)
        {
            Assert.Equal(OutWithTwoEntries, await OutAsync(s, copy).ConfigureAwait(false));
        }

        // Numbers of parameters differ with the number of tables; what is asked doesn't.
        var reads = texts.Where(IsRead).GroupBy(Shape).ToDictionary(g => g.Key, g => g.Count());
        return (texts.Count, reads);

        static bool IsRead(string text)
            => !text.Contains("INSERT", StringComparison.OrdinalIgnoreCase) && !text.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase)
               && !text.Contains("MERGE", StringComparison.OrdinalIgnoreCase) && !text.Contains("sp_getapplock", StringComparison.OrdinalIgnoreCase);

        static string Shape(string text)
        {
            var one = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
            one = System.Text.RegularExpressions.Regex.Replace(one, @"@\w+(, ?@\w+)*", "@");
            return one.Length > 170 ? one[..170] : one;
        }
    }

    private static async Task<long> StoreAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s, int column)
    {
        var cell = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
            db.CellValues.Where(c => c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == column && c.ValueNumeric == Input)
                .Select(c => c.TableRowId)).ConfigureAwait(false);
        _ = await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlAsync(
            db.Database,
            $"UPDATE doc.CellValue SET ValueNumeric = {2 * Input} WHERE PeriodKey = {s.PeriodKey} AND TableRowId = {cell} AND ColumnDefId = {column}")
            .ConfigureAwait(false);
        return cell;
    }
}
