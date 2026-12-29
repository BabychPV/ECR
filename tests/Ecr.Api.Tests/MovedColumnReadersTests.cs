// tests/Ecr.Api.Tests/MovedColumnReadersTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;

namespace Ecr.Api.Tests;

/// <summary>
/// F10, B12: a move to a new version "from a month on" that gives the permit column, or its table, another code. The permit changes of the document go
/// to the new code for all months, so everything that reads or writes them in a month before the move has to find them by the rename.
/// </summary>
[Collection("SqlServer")]
public sealed class MovedColumnReadersTests(SqlServerFixture sql)
{
    /// <summary>The month before the move that two permits share.</summary>
    private const int February = 209902;

    /// <summary>The first month on the new version.</summary>
    private const int March = 209903;

    /// <summary>The world of a move from a month on, with its application.</summary>
    private readonly DocumentVersionMigrationTests _move = new(sql);

    /// <summary>The permit of a month is the one of its last day, before the move and after it: the move only gives another code.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B12")]
    public async Task A_report_of_a_month_before_the_move_finds_its_permit_when_the_column_or_its_table_was_renamed(bool renamedTable)
    {
        using var w = await PermitWorldAsync(renamedTable).ConfigureAwait(true);
        var before = await _move.PermitsOfMonthsAsync(w, 209901, 209904).ConfigureAwait(true);
        var rest = "L5REST" + w.S.Tag;
        Assert.Equal([$"209901|L5JAN{w.S.Tag}", $"209902|{rest}", $"209903|{rest}", $"209904|{rest}"], before);

        await MoveAsync(w, renamedTable).ConfigureAwait(true);

        Assert.Equal(before, await _move.PermitsOfMonthsAsync(w, 209901, 209904).ConfigureAwait(true));
    }

    /// <summary>The same on the page: February, before the move, shows the change of its permit like March does.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B12")]
    public async Task The_page_of_a_month_before_the_move_shows_the_permit_history_when_the_column_or_its_table_was_renamed(bool renamedTable)
    {
        using var w = await PermitWorldAsync(renamedTable).ConfigureAwait(true);
        var before = await HistoryAsync(w, February).ConfigureAwait(true);
        Assert.Equal(2, before.Count);

        await MoveAsync(w, renamedTable).ConfigureAwait(true);

        Assert.Equal(before, await HistoryAsync(w, March).ConfigureAwait(true));
        Assert.Equal(before, await HistoryAsync(w, February).ConfigureAwait(true));
    }

    /// <summary>The check of February still asks to divide the number of the row between the two permits of the month.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F10")]
    public async Task The_check_of_a_month_before_the_move_sees_the_permit_change_when_the_column_or_its_table_was_renamed(bool renamedTable)
    {
        using var w = await PermitWorldAsync(renamedTable).ConfigureAwait(true);
        await MoveAsync(w, renamedTable).ConfigureAwait(true);

        var findings = await L5FindingsAsync(w, February).ConfigureAwait(true);

        Assert.Contains(
            findings,
            f => f.GetProperty("ruleCode").GetString() == "PERMIT-SPLIT" && f.GetProperty("rowKey").GetString() == w.Instances[February].RowKeys[0]);
    }

    /// <summary>A change of the permit entered in February goes beside the change that is there, under the column of today, where it is read from.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F10")]
    public async Task A_permit_change_entered_in_a_month_before_the_move_joins_the_others_when_the_column_or_its_table_was_renamed(bool renamedTable)
    {
        L5PermitArrange? permit = null;
        using var w = await PermitWorldAsync(renamedTable, p => permit = p).ConfigureAwait(true);
        await MoveAsync(w, renamedTable).ConfigureAwait(true);

        using var response = await w.Client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{w.DocumentId}/permit-history/rows", UriKind.Relative),
            new
            {
                tableInstanceId = w.Instances[February].TableInstanceId,
                rowKey = w.Instances[February].RowKeys[0],
                columnCode = permit!.ColumnCode,
                registryEntryId = permit.LateId,
                validFrom = "2099-02-20",
            }).ConfigureAwait(true);

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {w.App.ErrorsText}");
        using var answer = JsonDocument.Parse(body);
        Assert.Equal(3, answer.RootElement.GetProperty("permits").GetArrayLength());
        Assert.Equal(
            [(w.S.TargetTableDefId, permit.TargetColumnId), (w.S.TargetTableDefId, permit.TargetColumnId)],
            await TargetsAsync(w).ConfigureAwait(true));
    }

    /// <summary>Row 1 has a permit that changes in February; the new version has the permit column, or its table, under another code. Not moved yet.</summary>
    private Task<FromMonthWorld> PermitWorldAsync(bool renamedTable, Action<L5PermitArrange>? arranged = null)
        => _move.ArrangeFromMonthAsync(new FromMonthOptions
        {
            Target = renamedTable ? Target.TableRenamed : Target.AddsC4Only,
            OpenPeriods = [February, March],
            Migrate = false,
            BeforeMigrateAsync = async x =>
            {
                await _move.L2GrantAsync(x, "Registry.View", "Document.Import").ConfigureAwait(false);
                var permit = await _move.L5ArrangeRowPermitHistoryAsync(x, targetCode: renamedTable ? null : "PRX" + x.S.Tag).ConfigureAwait(false);
                arranged?.Invoke(permit);
                x.App.Services.GetRequiredService<IPermitRegistryIndex>().Invalidate();
            },
        });

    private async Task MoveAsync(FromMonthWorld w, bool renamedTable)
    {
        Assert.Equal(renamedTable, w.S.SourceTableCode != w.S.TargetTableCode);
        object? renames = renamedTable
            ? null   // the world names the renamed table itself
            : new[]
            {
                new
                {
                    fromTableCode = w.S.SourceTableCode,
                    toTableCode = w.S.SourceTableCode,
                    sheetCode = (string?)null,
                    columns = new[] { new { fromColumnCode = "PRM" + w.S.Tag, toColumnCode = "PRX" + w.S.Tag } },
                },
            };
        await MigrateFromMonthAsync(w, renames).ConfigureAwait(false);

        // The world is the one meant: the change lies in the table of the new version, for all months.
        var (table, _) = Assert.Single(await TargetsAsync(w).ConfigureAwait(false));
        Assert.Equal(w.S.TargetTableDefId, table);
    }

    /// <summary>The table and the column each permit change of the document lies under.</summary>
    private async Task<List<(int Table, int Column)>> TargetsAsync(FromMonthWorld w)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var segments = await db.PermitSegments.AsNoTracking().Where(s => s.DocumentId == w.DocumentId).OrderBy(s => s.ValidFrom)
            .Select(s => new { s.TableDefId, s.ColumnDefId }).ToListAsync().ConfigureAwait(false);
        return [.. segments.Select(s => (s.TableDefId!.Value, s.ColumnDefId!.Value))];
    }

    /// <summary>The permits of row 1 as the page of the month lists them.</summary>
    private static async Task<List<string>> HistoryAsync(FromMonthWorld w, int periodKey)
    {
        var history = await L2PermitHistoryAsync(w, periodKey).ConfigureAwait(false);
        return
        [
            .. history.GetProperty("rows").EnumerateArray()
                .Where(r => r.GetProperty("rowKey").GetString() == w.Instances[February].RowKeys[0] && r.GetProperty("permitSource").GetString() == "row")
                .SelectMany(r => r.GetProperty("permits").EnumerateArray())
                .Select(p => p.GetProperty("registryEntryId").GetRawText()),
        ];
    }
}
