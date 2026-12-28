using System.Globalization;
using System.Net;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F222: a move of the template from a month on takes the permit changes of the document to the new version for all months, and the months before it
/// stay on the old one. A report by permit still has to find the changes of such a month, or its numbers go to a permit that was over.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>
    /// February of row 1 lies before the move; its permit changes on the 15th. The typed number, the formula number and the result of a methodology
    /// belong to the permit of the last day; February divided by hand gives a line for each part.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F222")]
    public async Task A_report_of_a_month_before_the_move_finds_the_permit_of_its_last_day()
    {
        var (w, _) = await L5ArrangePermitWorldAsync().ConfigureAwait(true);
        using (w)
        {
            var february = w.Instances[209902];
            var numbers = $"SELECT CONCAT(PermitEntryCode, N'|', PartNo, N'|', FORMAT(ValueNumeric, N'0.##', N'en-US')) FROM rpt.v_DocumentNumbersByPermit "
                          + $"WHERE DocumentId = {w.DocumentId} AND PeriodKey = 209902 AND RowKey = N'{february.RowKeys[0]}' AND ColumnCode = N'{SharedColumn(w)}' ORDER BY PartNo";
            var rest = "L5REST" + w.S.Tag;

            Assert.Equal([$"{rest}||902"], await TextsAsync(numbers).ConfigureAwait(true));

            await TextsAsync($"""
                DECLARE @run bigint, @version int;
                INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'F222{w.S.Tag}', N'{"{}"}');
                INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId) VALUES (SCOPE_IDENTITY(), N'1', 0, 0, '2099-02-10', {w.S.UserId});
                SET @version = SCOPE_IDENTITY();
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                VALUES ({w.ProjectId}, 209902, {w.DocumentId}, N'Current', '2099-02-10', '2099-02-10');
                SET @run = SCOPE_IDENTITY();
                INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, DocumentId, TableInstanceId, SourceRowKey, OutputCode, Value, UnitId)
                VALUES (NEXT VALUE FOR calc.CalculationResultSeq, 209902, @run, @version, {w.DocumentId}, {february.TableInstanceId}, N'{february.RowKeys[0]}', N'OUT', 7,
                        (SELECT MIN(Id) FROM uom.Unit));
                """).ConfigureAwait(true);
            Assert.Equal(
                [$"{rest}|row"],
                await TextsAsync($"SELECT CONCAT(PermitEntryCode, N'|', PermitSource) FROM rpt.v_CalculationResult WHERE DocumentId = {w.DocumentId} AND MethodologyCode = N'F222{w.S.Tag}'")
                    .ConfigureAwait(true));

            await DivideFebruaryAsync(w).ConfigureAwait(true);
            Assert.Equal([$"{rest}|1|500", $"{rest}|2|402"], await TextsAsync(numbers).ConfigureAwait(true));
        }
    }

    /// <summary>The changes go to the version of the last move, so a month can be two versions behind them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F222")]
    public async Task After_two_moves_a_report_finds_the_permit_in_the_months_of_all_three_versions()
    {
        using var w = await PermitReportWorldAsync().ConfigureAwait(true);
        var now = new DateTime(2099, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        int third;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            third = await new TemplateVersionStore(db).CloneAsync(w.TargetVersionId, $"3.0.0.{w.S.Tag}", 1, now, CancellationToken.None).ConfigureAwait(true);
            (await db.TemplateVersions.SingleAsync(v => v.Id == third).ConfigureAwait(true)).Publish(1, now);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using (var moved = await PostRangeAsync(w.Client, w.S with { TargetVersionId = third }, dryRun: false, "FromMonth", 209904).ConfigureAwait(true))
        {
            var body = await moved.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {body} {w.App.ErrorsText}");
        }

        Assert.Equal(
            "3",
            Assert.Single(await TextsAsync(
                $"SELECT COUNT(DISTINCT TableDefId) FROM doc.TableInstance WHERE DocumentId = {w.DocumentId} AND PeriodKey BETWEEN 209902 AND 209904").ConfigureAwait(true)));
        var rest = "L5REST" + w.S.Tag;
        Assert.Equal(
            [$"209901|L5JAN{w.S.Tag}", $"209902|{rest}", $"209903|{rest}", $"209904|{rest}"],
            await PermitsOfMonthsAsync(w, 209901, 209904).ConfigureAwait(true));
    }

    /// <summary>Parts entered before the move keep the ids of the old version, the changes that say how many parts there are do not.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F222")]
    public async Task A_month_divided_by_hand_before_the_move_stays_divided_in_the_report()
    {
        using var w = await PermitReportWorldAsync(DivideFebruaryAsync).ConfigureAwait(true);

        Assert.Equal(
            [$"L5REST{w.S.Tag}|1|500", $"L5REST{w.S.Tag}|2|402"],
            await TextsAsync(
                "SELECT CONCAT(PermitEntryCode, N'|', PartNo, N'|', FORMAT(ValueNumeric, N'0.##', N'en-US')) FROM rpt.v_DocumentNumbersByPermit "
                + $"WHERE DocumentId = {w.DocumentId} AND PeriodKey = 209902 AND ColumnCode = N'{SharedColumn(w)}' ORDER BY PartNo").ConfigureAwait(true));
    }

    /// <summary>The copy of the sheet has the same rows and a change of its own: after the move each keeps its own permit.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F222")]
    public async Task After_the_move_the_original_and_its_copy_each_have_their_own_permit()
    {
        using var w = await PermitReportWorldAsync(async x =>
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var original = await db.DocumentSheets
                .SingleAsync(s => s.DocumentId == x.DocumentId && s.CopyOfId == null && s.SheetDefId == x.S.Doc.SheetDefId).ConfigureAwait(true);
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync().ConfigureAwait(true);

            var february = x.Instances[209902];
            await TextsAsync($"""
                DECLARE @i bigint, @r bigint;
                SET @i = NEXT VALUE FOR doc.TableInstanceSeq;
                SET @r = NEXT VALUE FOR doc.TableRowSeq;
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, CreatedAt, ModifiedAt)
                SELECT PeriodKey, @i, DocumentId, TableDefId, {copy.Id}, CreatedAt, ModifiedAt FROM doc.TableInstance WHERE PeriodKey = 209902 AND Id = {february.TableInstanceId};
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
                SELECT PeriodKey, @r, @i, RowKey, RowDefId, Ordinal, ModifiedAt FROM doc.TableRow WHERE PeriodKey = 209902 AND Id = {february.RowIds[0]};
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueRegistryEntryId, IsEmpty)
                SELECT PeriodKey, @r, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueRegistryEntryId, IsEmpty
                  FROM doc.CellValue WHERE PeriodKey = 209902 AND TableRowId = {february.RowIds[0]};
                INSERT INTO doc.PermitSegment (DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, ValidFrom, RegistryEntryId, CreatedByUserId, CreatedAt)
                SELECT s.DocumentId, s.TableDefId, {copy.Id}, s.RowKey, s.ColumnDefId, s.ValidFrom,
                       (SELECT e.Id FROM dic.RegistryEntry AS e WHERE e.Code = N'L5LATE{x.S.Tag}'), s.CreatedByUserId, s.CreatedAt
                  FROM doc.PermitSegment AS s WHERE s.DocumentId = {x.DocumentId} AND s.SheetCopyId IS NULL;
                """).ConfigureAwait(true);
        }).ConfigureAwait(true);

        Assert.Equal(
            [$"1|L5REST{w.S.Tag}", $"2|L5LATE{w.S.Tag}"],
            await TextsAsync(
                "SELECT CONCAT(SheetCopyOrdinal, N'|', PermitEntryCode) FROM rpt.v_DocumentNumbersByPermit "
                + $"WHERE DocumentId = {w.DocumentId} AND PeriodKey = 209902 AND ColumnCode = N'{SharedColumn(w)}' ORDER BY SheetCopyOrdinal").ConfigureAwait(true));
    }

    /// <summary>The control: without a change of the permit the move alters nothing, each month has the permit written in its row or in the year.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F222")]
    public async Task A_document_without_changes_of_the_permit_keeps_its_report_over_the_move()
    {
        List<string> before = [];
        using var w = await PermitReportWorldAsync(async x =>
        {
            await TextsAsync($"DELETE FROM doc.PermitSegment WHERE DocumentId = {x.DocumentId}").ConfigureAwait(true);
            before = await PermitsOfMonthsAsync(x, 209901, 209902).ConfigureAwait(true);
        }).ConfigureAwait(true);

        Assert.Equal([$"209901|L5JAN{w.S.Tag}", $"209902|L5JAN{w.S.Tag}"], before);
        Assert.Equal(before, await PermitsOfMonthsAsync(w, 209901, 209902).ConfigureAwait(true));
    }

    /// <summary>The move, then the real archive procedure: the archived months of both versions have the same permits as before.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F222")]
    public async Task An_archived_year_that_moved_has_the_same_permits_as_before_it_was_archived()
    {
        const int Year = 2042;
        var (first, last) = ProjectUnarchiving.RangeOf(Year);
        await PartitionBounds.EnsureAsync(sql.ConnectionString, first, last).ConfigureAwait(true);
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            Periods = [first, first + 1, first + 2, first + 3],
            FromPeriodKey = first + 2,
            BeforeMigrateAsync = async x =>
            {
                await L5ArrangeRowPermitHistoryAsync(x, Year).ConfigureAwait(true);
                x.App.Services.GetRequiredService<IPermitRegistryIndex>().Invalidate();
            },
        }).ConfigureAwait(true);
        string[] expected =
            [$"{first}|L5JAN{w.S.Tag}", $"{first + 1}|L5REST{w.S.Tag}", $"{first + 2}|L5REST{w.S.Tag}", $"{first + 3}|L5REST{w.S.Tag}"];
        Assert.Equal(expected, await PermitsOfMonthsAsync(w, first, last).ConfigureAwait(true));

        try
        {
            await TextsAsync($"""
                UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {w.ProjectId};
                EXEC arc.usp_ArchiveYear @ProjectId = {w.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {first}, @ToPeriodKey = {last};
                """).ConfigureAwait(true);
            Assert.Equal(
                "0", Assert.Single(await TextsAsync($"SELECT COUNT(*) FROM doc.TableInstance WHERE DocumentId = {w.DocumentId}").ConfigureAwait(true)));

            Assert.Equal(expected, await PermitsOfMonthsAsync(w, first, last).ConfigureAwait(true));
        }
        finally
        {
            await CleanArchivedYearAsync(w.S, first, last).ConfigureAwait(true);
        }
    }

    /// <summary>The world of the permit history with a step of the test's own before the move.</summary>
    private Task<FromMonthWorld> PermitReportWorldAsync(Func<FromMonthWorld, Task>? before = null)
        => ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = async x =>
            {
                await L5ArrangeRowPermitHistoryAsync(x).ConfigureAwait(false);
                x.App.Services.GetRequiredService<IPermitRegistryIndex>().Invalidate();
                if (before is not null)
                {
                    await before(x).ConfigureAwait(false);
                }
            },
        });

    /// <summary>The permit of the number of row 1, for each month.</summary>
    internal Task<List<string>> PermitsOfMonthsAsync(FromMonthWorld w, int from, int to)
        => TextsAsync(
            "SELECT CONCAT(PeriodKey, N'|', PermitEntryCode) FROM rpt.v_DocumentNumbersByPermit "
            + $"WHERE DocumentId = {w.DocumentId} AND PeriodKey BETWEEN {from} AND {to} AND ColumnCode = N'{SharedColumn(w)}' AND ValueNumeric IS NOT NULL ORDER BY PeriodKey");

    private async Task<List<string>> TextsAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
#pragma warning disable CA2100 // ids, tags and row keys of the test itself
        command.CommandText = query;
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var texts = new List<string>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            texts.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return texts;
    }
}
