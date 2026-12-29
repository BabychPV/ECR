// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewGenerationWorkTests.cs
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// perf-report-views-job-blocks-recalc (RECALC-SQL-PROFILE-1219 S6): the background regeneration of the rpt views of all
/// templates took 624 s (column-by-column loop, 143 k iterations) and slowed a month recalculation from 4 s to 36 s.
/// Rule: for any number of templates and columns the generation is set-based (statements per view do not grow with columns),
/// runs only for changed template versions, gives byte-identical views and holds nothing the calculation needs.
/// </summary>
/// <remarks>
/// Own database: the "all templates" run reads every published template, and the shared collection database holds
/// deliberately clashing templates (50409). Mutations (local only): (1) in <c>05-rpt-views.sql</c> drop the per-version skip
/// (<c>AND 1 = 0</c> in its condition) - the AC-2 test turns red; (2) put a per-column statement back into the column
/// fragment step (e.g. a <c>WHILE</c> over <c>@cols</c> with one <c>SELECT</c>) - the AC-P test turns red; (3) change one
/// literal in a column fragment (<c>N' AS v'</c> -> <c>N' AS w'</c>) - the AC-4 parity test turns red.
/// </remarks>
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class ReportViewGenerationWorkTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    private const string OwnSheetRule = "NOT (mo.[_Month] > 0 AND mo.[_Month] <> w.[_PeriodKey] % 100";

    private const string LateRowRule = "EXISTS (SELECT 1 FROM rpt.fn_LateRow(";

    /// <summary>A later month keeps a row of a year table only where the page shows it (fx-year-table-stale-copy-in-wide-view).</summary>
    private const string LeftoverRule = "(ti.SheetCopyId IS NOT NULL OR p.PeriodKind <> 0) AND ";

    /// <summary>Where a month lies, by the log of transfers: a join and a condition of each part.</summary>
    private static readonly string[] ArchivedMonthLines = ["LEFT JOIN rpt.fn_ArchivedMonths() AS am ", "AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey"];

    /// <summary>The condition of the archive part now, and the one before it.</summary>
    private const string ArchivePart = "AND am.PeriodKey = ti.PeriodKey";

    private const string ArchivePartBefore = "AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS hot WHERE hot.PeriodKey = ti.PeriodKey AND hot.Id = ti.Id)";

    /// <summary>F252: the rows and cells of the owner months are looked up by key; golden leaves the way to the server.</summary>
    private static readonly (string Now, string Before)[] OwnerSeeks =
    [
        ("JOIN doc.TableRow AS ow WITH (FORCESEEK) ON ", "JOIN doc.TableRow AS ow ON "),
        ("JOIN doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) ON x.PeriodKey = ow.PeriodKey ", "JOIN doc.CellValue AS x ON x.PeriodKey = ow.PeriodKey "),
    ];

    /// <summary>The own run is not read for a row of a year sheet, whose numbers come from the owner months.</summary>
    private const string OwnRunLeftOut = " AND NOT (p.PeriodKind = 0 AND ti.SheetCopyId IS NULL)";

    /// <summary>The reading of the owner months' results, in the text of main and in the present one.</summary>
    private static readonly Regex OwnerMonths = new(@"FROM \(SELECT t\.(ProjectId, t\.)?DocumentId, t\.Yr,.*?\) AS t\) AS q", RegexOptions.Singleline);

    private const string GoldenProcedure = "rpt.usp_GenerateTemplateViews_GoldenMain1221";

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_viewwork");

    public Task InitializeAsync() => _sql.InitializeAsync();

    public Task DisposeAsync() => _sql.DisposeAsync();

    /// <summary>A published template version built by <see cref="CreateTemplateAsync"/>.</summary>
    private sealed record Built(int TemplateId, string TemplateCode, List<int> VersionIds, List<int> TableIds);

    /// <summary>Column specification: type, month (null - not a month column).</summary>
    private sealed record Col(string Code, CellDataType Type, byte? Month = null);

    /// <summary>
    /// AC-4 + AC-U: a template with several column types and TWO published versions (per-month copies and year layout, with
    /// month Calculated columns), and a second template created here (PerPeriodInstance with a predicate binding: the per-row
    /// rv branch). The procedure of main (golden, per-column loop) builds the views first; the current procedure, run on the
    /// same input, must find every view text identical ("Unchanged": no DDL) and leave <c>sys.sql_modules</c> and the slot map
    /// byte-for-byte as they were. Both values of the month-routing flag.
    /// </summary>
    [Fact]
    [Trait("Requirement", "ФВ-10.2")]
    public async Task Views_are_byte_identical_to_the_main_procedure_for_several_columns_versions_and_templates()
    {
        var a = await CreateTemplateAsync("PA", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.MonthsInColumns, MixedColumns(withMonthCalc: false)),
            (TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns, MixedColumns(withMonthCalc: true)),
        ], extraYearTable: true);
        var b = await CreateTemplateAsync("PB", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance,
             [new Col("S1", CellDataType.String), new Col("N1", CellDataType.Decimal), new Col("K1", CellDataType.Calculated),
              new Col("K2", CellDataType.Calculated), new Col("F1", CellDataType.Formula), new Col("F1_Text", CellDataType.String)]),
        ]);
        await BindAsync(b.TableIds[0], "K1", "{}");
        await BindAsync(b.TableIds[0], "K2", "{\"1\":\"x\"}");
        await BindAsync(a.TableIds[0], "C8", "{}");

        await InstallGoldenAsync();
        var versions = a.VersionIds.Concat(b.VersionIds).ToList();
        var prefixes = new[] { $"v_{a.TemplateCode}_", $"v_{b.TemplateCode}_" };

        foreach (var routing in new[] { false, true })
        {
            foreach (var v in versions)
            {
                await ExecAsync($"EXEC {GoldenProcedure} @TemplateVersionId = {v}, @MonthRouting = {(routing ? 1 : 0)}");
            }

            var golden = await SnapshotAsync(prefixes);
            Assert.True(golden.Views.Count >= 8, $"views: {golden.Views.Count}");

            // The first run puts in the condition of the late rows, which golden does not know; the second finds nothing to do.
            var actions = new List<string>();
            foreach (var again in new[] { false, true })
            {
                actions.Clear();
                foreach (var v in versions)
                {
                    actions.AddRange(await ActionsAsync(
                        $"EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = {v}, @MonthRouting = {(routing ? 1 : 0)}", 2));
                }

                Assert.All(actions, x => Assert.True(x == "Unchanged" || (!again && x == "Altered"), x));
            }

            // F170: the names of the sheet, one column for each language, are not in golden; what they hold is asked in RptNameViewTests. Nor is the mark of F13.
            var made = await SnapshotAsync(prefixes);
            Assert.All(made.Views, view => Assert.Contains("[_SheetName_en]", view.Value, StringComparison.Ordinal));
            var current = made with
            {
                Views = made.Views.ToDictionary(v => v.Key, v => Regex.Replace(v.Value, @",\r?\n[^\n]*\[(_SheetName_\w+|_AddedAfterApproval)\]", string.Empty), StringComparer.Ordinal),
            };
            Assert.Equal(golden.Views.Keys.Order(StringComparer.Ordinal), current.Views.Keys.Order(StringComparer.Ordinal));
            var withRule = 0;
            var withLateRows = 0;
            var withSheetFirst = 0;
            var withoutOwnRun = 0;
            var withOwnRun = 0;
            foreach (var (name, goldenText) in golden.Views)
            {
                var text = WithoutOwnerSource(goldenText);
                // Three meant differences: where a month lies follows the log of transfers; the rows by month of a monthly version take each
                // month only from its own sheet; the first month leaves out the rows added after its approval. Golden knows none of them;
                // without them the texts are the same.
                var followsLog = current.Views[name];
                var bare = string.Join('\n', followsLog.Split('\n').Where(l => !ArchivedMonthLines.Any(x => l.Contains(x, StringComparison.Ordinal))))
                    .Replace(ArchivePart, ArchivePartBefore, StringComparison.Ordinal)
                    .Replace(" AND ISJSON(g.NameOverrideL10n) = 1", string.Empty, StringComparison.Ordinal)   // F238: a name that is no JSON is no name
                    .Replace(LeftoverRule, string.Empty, StringComparison.Ordinal);
                Assert.True(name.EndsWith("_m", StringComparison.Ordinal) || bare.Length < followsLog.Length, $"view {name} does not ask where a month lies");
                var lines = bare.Split('\n');
                var now = string.Join('\n', lines.Where(l => !l.Contains(LateRowRule, StringComparison.Ordinal)));
                withLateRows += now.Length == bare.Length ? 0 : 1;
                var rule = name.EndsWith("_m", StringComparison.Ordinal) ? now.IndexOf(OwnSheetRule, StringComparison.Ordinal) : -1;
                if (rule >= 0)
                {
                    withRule++;
                    now = now[..now.LastIndexOf("WHERE", rule, StringComparison.Ordinal)].TrimEnd() + ";";
                }

                if (AssertOwnRunLeftOutOnlyWhereReplaced(name, now))
                {
                    withoutOwnRun++;
                }
                else
                {
                    withOwnRun++;
                }

                now = OwnerSeeks.Aggregate(WithoutOwnerSource(now), (t, seek) => t.Replace(seek.Now, seek.Before, StringComparison.Ordinal));

                // Where a join hint fixes the order, the sheet is joined before the rows: the same lines in another place.
                if (now.Contains(" HASH JOIN ", StringComparison.Ordinal) || now.Contains(" LOOP JOIN ", StringComparison.Ordinal))
                {
                    withSheetFirst += string.Equals(text, now, StringComparison.Ordinal) ? 0 : 1;
                    Assert.Equal(text.Split('\n').Order(StringComparer.Ordinal), now.Split('\n').Order(StringComparer.Ordinal));
                    continue;
                }

                Assert.True(string.Equals(text, now, StringComparison.Ordinal), $"view {name} differs (routing {routing})");
            }

            Assert.True(withRule > 0, "no view by month of a monthly version");
            Assert.True(withLateRows > 0, "no view of a monthly version leaves out the late rows");
            Assert.True(withSheetFirst > 0, "no view joins the sheet before the rows");
            Assert.True(withoutOwnRun > 0, "no view takes all its numbers from the owner months");
            Assert.True(withOwnRun > 0, "no view reads its own run");

            Assert.Equal(golden.Slots, current.Slots);
        }
    }

    /// <summary>
    /// A fourth meant difference (perf-report-view-own-run-join): the results of the owner months are read before the bindings, for the project
    /// asked, and the own run is not read where they replace it. The order of that text is left out on both sides; which table, columns and
    /// approval's set it reads stays in the comparison, and so does what the columns bring. When the own run is left out is asked by
    /// <see cref="AssertOwnRunLeftOutOnlyWhereReplaced"/>; the rows and pages have their own tests (ReportViewYearComputedTests).
    /// </summary>
    private static string WithoutOwnerSource(string text)
    {
        var result = OwnerMonths.Replace(text, m => $"FROM ({OwnerSourceReads(m.Value)}) AS q");
        foreach (var part in new[]
                 {
                     "k.ProjectId, ", "q.ProjectId, ", "c.ProjectId, ", "od.ProjectId, ", "orv.ProjectId = d.ProjectId AND ", "fam.ProjectId = d.ProjectId AND ",
                     OwnRunLeftOut,
                 })
        {
            result = result.Replace(part, string.Empty, StringComparison.Ordinal);
        }

        return result;
    }

    /// <summary>What the results of the owner months are read for: the table, the bindings' table and columns, the approval and its set.</summary>
    private static string OwnerSourceReads(string source)
    {
        string[] patterns =
        [
            @"\boi\.TableDefId = \d+", @"\bbb\.TableDefId = \d+", @"\bbb\.ColumnDefId IN \([^)]*\)", @"\bbb\.IsActive = 1",
            @"\boi\.SheetCopyId IS NULL", @"LEFT JOIN wf\.ApprovalState AS oa ON [^\r\n]*", @"\bb\.SetId = [^\r\n]*",
        ];
        return string.Join("; ", patterns.Select(p =>
        {
            var found = Regex.Matches(source, p).Select(m => m.Value.TrimEnd()).ToList();
            Assert.True(found.Count == 1, $"{found.Count} times {p} in: {source}");
            return found[0];
        }));
    }

    /// <summary>
    /// The own run may be left out only in a view whose calculated columns ALL take the results of the owner months; one column more in the
    /// list of the own run, and leaving it out would empty that column.
    /// </summary>
    private static bool AssertOwnRunLeftOutOnlyWhereReplaced(string name, string text)
    {
        static List<string> Columns(string part)
            => Regex.Matches(part, @"\bbb?\.ColumnDefId IN \(([^)]*)\)").Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

        var owner = OwnerMonths.Matches(text).SelectMany(m => Columns(m.Value)).Distinct(StringComparer.Ordinal).ToList();
        var own = Columns(OwnerMonths.Replace(text, string.Empty));
        var replaced = owner.Count > 0 && owner.SequenceEqual(own, StringComparer.Ordinal);
        Assert.True(
            replaced == text.Contains(OwnRunLeftOut, StringComparison.Ordinal),
            $"view {name}: own run left out: {!replaced}; columns of the owner months [{string.Join(" | ", owner)}], of the own run [{string.Join(" | ", own)}]");
        return replaced;
    }

    /// <summary>
    /// AC-2 + AC-U: the "all templates, only if changed" run (application start, ReportViewsJob) regenerates only the
    /// template versions whose inputs changed. A new template elsewhere (the global fingerprint changes) leaves the unchanged
    /// versions and templates untouched: no DDL (modify_date unchanged), rows "Skipped"; a changed column regenerates only
    /// its own version; a re-run with no change is skipped as a whole.
    /// </summary>
    [Fact]
    [Trait("Requirement", "ФВ-10.2")]
    public async Task Only_changed_template_versions_are_regenerated_and_a_rerun_without_changes_does_no_work()
    {
        var a = await CreateTemplateAsync("SA", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.MonthsInColumns, MixedColumns(withMonthCalc: false)),
            (TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns, MixedColumns(withMonthCalc: true)),
        ]);
        var b = await CreateTemplateAsync("SB", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance, [new Col("N1", CellDataType.Decimal), new Col("N2", CellDataType.Decimal)]),
        ]);

        var first = await RunAllAsync();
        Assert.Contains("Created", first.Template);
        var aViews = await ViewsAsync($"v_{a.TemplateCode}_");
        var bViews = await ViewsAsync($"v_{b.TemplateCode}_");
        var aDates = await ModifyDatesAsync(aViews);
        var bDates = await ModifyDatesAsync(bViews);
        Assert.Equal(["Skipped"], (await RunAllAsync()).Template);

        // A third template: the global inputs changed, A and B did not.
        var c = await CreateTemplateAsync("SC", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance, [new Col("N1", CellDataType.Decimal)]),
        ]);
        var afterNew = await RunAllAsync();
        Assert.Contains("Created", afterNew.Template);
        Assert.Equal(a.TableIds.Count + b.TableIds.Count, afterNew.Template.Count(x => x == "Skipped"));
        Assert.DoesNotContain("Altered", afterNew.Template);
        Assert.DoesNotContain("Unchanged", afterNew.Template);
        Assert.Contains(afterNew.Stable, x => x.View.StartsWith($"v_{a.TemplateCode}_", StringComparison.Ordinal) && x.Action == "Skipped");
        Assert.Contains(afterNew.Stable, x => x.View.StartsWith($"v_{b.TemplateCode}_", StringComparison.Ordinal) && x.Action == "Skipped");
        Assert.Contains(afterNew.Stable, x => x.View.StartsWith($"v_{c.TemplateCode}_", StringComparison.Ordinal) && x.Action == "Created");
        Assert.Equal(aDates, await ModifyDatesAsync(aViews));
        Assert.Equal(bDates, await ModifyDatesAsync(bViews));

        // Nothing changed since: the whole run is skipped.
        Assert.Equal(["Skipped"], (await RunAllAsync()).Template);

        // A column of B's version is dropped (soft delete): only B is regenerated.
        await ExecAsync(FrozenStructure.RemoveColumns($"TableDefId = {b.TableIds[0]} AND Code LIKE N'N2%'"));
        var afterDrop = await RunAllAsync();
        Assert.Contains("Altered", afterDrop.Template);
        Assert.Equal(a.TableIds.Count + 1, afterDrop.Template.Count(x => x == "Skipped"));
        Assert.Equal(aDates, await ModifyDatesAsync(aViews));
        Assert.Contains(afterDrop.Stable, x => x.View.StartsWith($"v_{a.TemplateCode}_", StringComparison.Ordinal) && x.Action == "Skipped");
        Assert.DoesNotContain(afterDrop.Stable, x => x.View.StartsWith($"v_{b.TemplateCode}_", StringComparison.Ordinal) && x.Action == "Skipped");
    }

    /// <summary>
    /// Review HIGH (#1446): a view written by anything other than this generator since it stored the fingerprint - an older
    /// generator after a rollback (deploy N+1, roll back to N, redeploy N+1), a manual ALTER VIEW - is regenerated, not
    /// skipped, although the inputs did not change. The other template stays skipped.
    /// </summary>
    [Fact]
    [Trait("Requirement", "ФВ-10.2")]
    public async Task A_view_rewritten_outside_the_generator_is_regenerated_not_skipped()
    {
        var a = await CreateTemplateAsync("RA", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance, [new Col("N1", CellDataType.Decimal), new Col("S1", CellDataType.String)]),
        ]);
        var b = await CreateTemplateAsync("RB", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance, [new Col("N1", CellDataType.Decimal)]),
        ]);
        var first = await RunAllAsync();
        Assert.Equal(["Skipped"], (await RunAllAsync()).Template);

        var stableA = first.Stable.Where(x => x.View.StartsWith($"v_{a.TemplateCode}_", StringComparison.Ordinal)).Select(x => x.View).ToList();
        var templateA = (await ViewsAsync($"v_{a.TemplateCode}_"))
            .Where(v => !v.EndsWith("_m", StringComparison.Ordinal) && !stableA.Contains(v)).ToList();
        Assert.NotEmpty(stableA);
        Assert.NotEmpty(templateA);
        var before = await SnapshotAsync([$"v_{a.TemplateCode}_"]);
        var bDates = await ModifyDatesAsync(await ViewsAsync($"v_{b.TemplateCode}_"));

        // "Rollback": another writer leaves both views in a different shape (same inputs, same fingerprint).
        foreach (var view in new[] { templateA[0], stableA[0] })
        {
            var old = new System.Text.RegularExpressions.Regex(@"CREATE\s+(OR\s+ALTER\s+)?VIEW", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Replace(before.Views[view], "ALTER VIEW", 1);
            await ExecAsync(old + "\n-- written by an older generator");
        }

        var after = await RunAllAsync();
        Assert.Contains("Altered", after.Template);
        Assert.Contains(after.Stable, x => x.View == stableA[0] && x.Action == "Altered");
        Assert.Equal(before.Views, (await SnapshotAsync([$"v_{a.TemplateCode}_"])).Views);
        Assert.Contains(after.Stable, x => x.View.StartsWith($"v_{b.TemplateCode}_", StringComparison.Ordinal) && x.Action == "Skipped");
        Assert.Equal(bDates, await ModifyDatesAsync(await ViewsAsync($"v_{b.TemplateCode}_")));
        Assert.Equal(["Skipped"], (await RunAllAsync()).Template);
    }

    /// <summary>
    /// An update runs the script again and adds migrations. When the views would get the same text, nothing is built: the update
    /// forgot every fingerprint before, so reports waited for minutes after each of them.
    /// </summary>
    [Fact]
    [Trait("Requirement", "ФВ-10.2")]
    public async Task An_update_that_changes_no_view_builds_none_again()
    {
        var a = await CreateTemplateAsync("UA", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.MonthsInColumns, MixedColumns(withMonthCalc: false)),
        ]);
        await RunAllAsync();
        var views = await ViewsAsync($"v_{a.TemplateCode}_");
        var dates = await ModifyDatesAsync(views);

        await RunViewScriptAsync(script => script);
        await ExecAsync("INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) VALUES (N'99991231235959_Synthetic', N'0')");

        var after = await RunAllAsync();
        Assert.Equal(["Skipped"], after.Template);
        Assert.Equal(["Skipped"], after.Stable.Select(x => x.Action));
        Assert.Equal(dates, await ModifyDatesAsync(views));
    }

    /// <summary>
    /// A view without room for names says so in its first lines, and the health card learns it from every run: also from the one after a restart
    /// that finds nothing changed, of one template or of all.
    /// </summary>
    [Fact]
    [Trait("Requirement", "rpt-names-row-size")]
    public async Task Views_without_room_for_names_are_told_again_when_nothing_changed()
    {
        var a = await CreateTemplateAsync("UN", [
            (TemplateLayout.YearWithMonthColumns, TableLayoutKind.MonthsInColumns, [.. Enumerable.Range(1, 430).Select(i => new Col($"D{i:000}", CellDataType.Decimal))]),
        ], extraYearTable: true);
        var view = $"v_{a.TemplateCode}_SH_TB";
        async Task<IReadOnlyList<KeyValuePair<string, int>>> SaidAsync(Func<ReportViewGenerator, Task> run)
        {
            var status = new ReportViewStatus();
            await using var db = _sql.CreateContext();
            await run(new ReportViewGenerator(db, status));
            return status.NamesLeftOut();
        }

        var made = await SaidAsync(g => g.GenerateAllAsync(onlyIfChanged: false, default));
        var dates = await ModifyDatesAsync([view]);

        var one = Assert.Single(made);
        Assert.Equal(view, one.Key);
        Assert.True(one.Value > 0);
        Assert.Equal(made, await SaidAsync(g => g.GenerateAllAsync(onlyIfChanged: true, default)));
        Assert.Equal(made, await SaidAsync(g => g.GenerateStableViewsAsync(a.TemplateId, a.VersionIds[0], default)));
        Assert.Equal(dates, await ModifyDatesAsync([view]));

        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT LEFT(OBJECT_DEFINITION(OBJECT_ID(N'rpt.[{view}]')), 1000)";
        var head = (string)(await command.ExecuteScalarAsync())!;
        Assert.Contains($"-- No room: {one.Value} names of links, sheets or rows left out", head, StringComparison.Ordinal);
        Assert.Contains("_SheetName_en", head, StringComparison.Ordinal);
    }

    /// <summary>
    /// The other side of the rule above: an update with another text of any generator builds every view again (its answer may differ),
    /// and a view whose text comes out the same is still not touched.
    /// </summary>
    [Theory]
    [Trait("Requirement", "ФВ-10.2")]
    [InlineData("PROCEDURE rpt.usp_GenerateTemplateViews")]
    [InlineData("PROCEDURE rpt.usp_GenerateStableViews")]
    [InlineData("PROCEDURE rpt.usp_GenerateMonthView")]
    [InlineData("FUNCTION rpt.fn_ViewBranchSources")]
    [InlineData("FUNCTION rpt.fn_ViewRowBytes")]
    [InlineData("FUNCTION rpt.fn_ViewBlockPack")]
    [InlineData("FUNCTION rpt.fn_ViewBlockRefs")]
    [InlineData("FUNCTION rpt.fn_ViewBlockLists")]
    [InlineData("FUNCTION rpt.fn_BlockViewName")]
    public async Task An_update_with_another_generator_builds_the_views_again(string generator)
    {
        var a = await CreateTemplateAsync("UG", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance, [new Col("N1", CellDataType.Decimal)]),
        ]);
        await RunAllAsync();
        var views = await ViewsAsync($"v_{a.TemplateCode}_");
        var dates = await ModifyDatesAsync(views);

        var created = $"CREATE OR ALTER {generator}";
        await RunViewScriptAsync(script =>
        {
            Assert.Contains(created, script, StringComparison.Ordinal);
            return script.Replace(created, "-- another generator\n" + created, StringComparison.Ordinal);
        });

        var after = await RunAllAsync();
        Assert.DoesNotContain("Skipped", after.Template);
        Assert.DoesNotContain(after.Stable, x => x.Action == "Skipped");
        Assert.Contains("Unchanged", after.Template);
        Assert.Equal(dates, await ModifyDatesAsync(views));
    }

    /// <summary>
    /// The worker stops while the views are being changed (here: the connection is cut when the LAST view of the set is written). Every
    /// view is then whole, old or new; the stable views of a table are all old or all new (F41: table by table, not the whole template); and the next run builds what is missing instead of
    /// taking the set for finished.
    /// </summary>
    [Theory]
    [Trait("Requirement", "ФВ-10.2")]
    [InlineData("usp_GenerateTemplateViews")]
    [InlineData("usp_GenerateStableViews")]
    public async Task A_build_cut_off_halfway_leaves_whole_views_and_is_done_again(string procedure)
    {
        var stable = procedure == "usp_GenerateStableViews";
        var a = await CreateTemplateAsync("UX", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.MonthsInColumns, MixedColumns(withMonthCalc: false)),
        ], extraYearTable: true);
        await RunAllAsync();
        var prefix = $"v_{a.TemplateCode}_";
        var old = await SnapshotAsync([prefix]);
        Assert.Equal(["Skipped"], (await RunAllAsync()).Template);

        await ExecAsync(FrozenStructure.RemoveColumns($"Code IN (N'C2', N'Y2') AND TableDefId IN ({string.Join(',', a.TableIds)})"));
        if (stable)
        {
            await ActionsAsync("EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = NULL, @OnlyIfChanged = 1", 2);
        }

        var before = await SnapshotAsync([prefix]);
        var last = $"{prefix}SH_YT" + (stable ? "" : "_v1_0");
        Assert.True(old.Views.ContainsKey(last), $"{last} is not among: {string.Join(", ", old.Views.Keys)}");

        // The trigger holds the build at the last view; it is a part of the build's own transaction, like the ALTER VIEW itself.
        await ExecAsync($"""
            CREATE TRIGGER tr_test_hold_view ON DATABASE FOR CREATE_VIEW, ALTER_VIEW AS
            IF EVENTDATA().value(N'(/EVENT_INSTANCE/ObjectName)[1]', N'sysname') = N'{last}'
                WAITFOR DELAY '00:05:00';
            """);
        try
        {
            await using var connection = new SqlConnection(_sql.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = $"EXEC rpt.{procedure} @TemplateVersionId = NULL, @OnlyIfChanged = 1";
            var build = command.ExecuteNonQueryAsync();

            // Cut the connection once the build stands inside the trigger, not after a guessed time.
            var held = $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = {connection.ServerProcessId} AND wait_type = N'WAITFOR'";
            for (var i = 0; i < 600 && !build.IsCompleted && (int)(await ScalarAsync(held))! == 0; i++)
            {
                await Task.Delay(200);
            }

            Assert.False(build.IsCompleted, "the build ended before it reached the last view");
            Assert.Equal(1, await ScalarAsync(held));
            await ExecAsync($"KILL {connection.ServerProcessId}");
            await Assert.ThrowsAnyAsync<SqlException>(() => build);
        }
        finally
        {
            await ExecAsync("DROP TRIGGER tr_test_hold_view ON DATABASE");
        }

        var cut = await SnapshotAsync([prefix]);
        Assert.Equal(before.Views[last], cut.Views[last]);
        if (stable)
        {
            // The table under way is as before, with all its views; the one before it is done.
            Assert.All(before.Views.Where(v => v.Key.StartsWith($"{prefix}SH_YT", StringComparison.Ordinal)), v => Assert.Equal(v.Value, cut.Views[v.Key]));
            Assert.NotEqual(before.Views[$"{prefix}SH_TB"], cut.Views[$"{prefix}SH_TB"]);
        }

        // The next run finishes the work: the same views as a build that nobody asked to skip anything.
        var again = await RunAllAsync();
        if (stable)
        {
            // The views of the versions were finished before the cut: only the stable ones are left to do.
            Assert.Equal(["Skipped"], again.Template);
        }
        else
        {
            Assert.NotEqual(["Skipped"], again.Template);
        }

        Assert.Contains(again.Stable, x => x.View == $"{prefix}SH_YT" && x.Action == "Altered");
        var finished = await SnapshotAsync([prefix]);
        Assert.NotEqual(before.Views[last], finished.Views[last]);
        if (stable)
        {
            Assert.All(finished.Views.Where(v => v.Key.StartsWith($"{prefix}SH_TB", StringComparison.Ordinal)), v => Assert.Equal(v.Value, cut.Views[v.Key]));
        }

        await ActionsAsync("EXEC rpt.usp_GenerateTemplateViews", 2);
        await ActionsAsync("EXEC rpt.usp_GenerateStableViews", 1);
        var forced = await SnapshotAsync([prefix]);
        Assert.Equal(forced.Views, finished.Views);
        Assert.Equal(forced.Slots, finished.Slots);
        Assert.Equal(["Skipped"], (await RunAllAsync()).Template);
    }

    /// <summary>Runs the script of the report views as an update does.</summary>
    private async Task RunViewScriptAsync(Func<string, string> edit)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", "05-rpt-views.sql"));
        foreach (var batch in Ecr.Infrastructure.Persistence.SqlBatches.Split(edit(script)))
        {
            await ExecAsync(batch);
        }
    }

    /// <summary>
    /// AC-P: the number of SQL statements the procedure executes for a view is the same for a table of 1 column and of 40
    /// columns (each executed statement returns its plan under <c>SET STATISTICS XML ON</c>). Before the set-based rewrite the
    /// column loop ran ~4 statements per column.
    /// </summary>
    [Fact]
    [Trait("Requirement", "ФВ-10.2")]
    public async Task Statements_per_generated_view_do_not_grow_with_the_number_of_columns()
    {
        var one = await CreateTemplateAsync("QA", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance, [new Col("N1", CellDataType.Decimal)]),
        ]);
        var many = await CreateTemplateAsync("QB", [
            (TemplateLayout.PerMonthCopies, TableLayoutKind.PerPeriodInstance,
             Enumerable.Range(1, 40).Select(i => new Col($"N{i}", CellDataType.Decimal)).ToList()),
        ]);

        var oneCount = await StatementCountAsync($"EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = {one.VersionIds[0]}");
        var manyCount = await StatementCountAsync($"EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = {many.VersionIds[0]}");

        Assert.True(oneCount > 0, "no statements counted");
        Assert.Equal(oneCount, manyCount);
    }

    /// <summary>
    /// Guard, not evidence of the speed-up (review MED #1446): it passes on main too. The generation never held a lock the
    /// calculation needs - the 36 s month press during IReportViewsJob was CPU/IO contention of the per-column loop, which
    /// AC-3 measures on a copy of live. The guard keeps it that way: a generation of both procedures held open in a
    /// transaction (Sch-M on its views, rpt.ViewSlot and rpt.ViewFingerprint rows, the template applock) does not stop what a
    /// recalculation step does - cell writes, reads of the template metadata and the calc tables - within a 2 s lock timeout.
    /// </summary>
    [Fact]
    [Trait("Requirement", "ФВ-10.2")]
    public async Task Guard_an_open_generation_holds_no_lock_the_calculation_needs()
    {
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(columnCount: 3, rowCount: 2,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        await PublishAsync(doc.TemplateVersionId);

        await using var generation = new SqlConnection(_sql.ConnectionString);
        await generation.OpenAsync();
        await using var tran = (SqlTransaction)await generation.BeginTransactionAsync();
        await using (var run = generation.CreateCommand())
        {
            run.Transaction = tran;
            run.CommandTimeout = 300;
            run.CommandText = $"""
                EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = {doc.TemplateVersionId}, @MonthRouting = 1;
                EXEC rpt.usp_GenerateStableViews @TemplateVersionId = {doc.TemplateVersionId}, @MonthRouting = 1;
                """;
            await using var reader = await run.ExecuteReaderAsync();
            while (await reader.NextResultAsync())
            {
            }
        }

        await using var calc = new SqlConnection(_sql.ConnectionString);
        await calc.OpenAsync();
        await using var step = calc.CreateCommand();
        step.CommandTimeout = 30;
        step.CommandText = $"""
            SET XACT_ABORT ON;
            SET LOCK_TIMEOUT 2000;
            BEGIN TRANSACTION;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            VALUES (202601, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 1.5);
            UPDATE doc.CellValue SET ValueNumeric = 2.5
             WHERE PeriodKey = 202601 AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]};
            SELECT COUNT(*) FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId WHERE s.TemplateVersionId = {doc.TemplateVersionId};
            SELECT COUNT(*) FROM cfg.CalculationBinding WHERE TableDefId = {doc.TableDefId};
            SELECT COUNT(*) FROM calc.CalculationResult WHERE PeriodKey = 202601 AND DocumentId = {doc.DocumentId};
            SELECT COUNT(*) FROM calc.CalculationRun WHERE PeriodKey = 202601 AND DocumentId = {doc.DocumentId};
            DELETE FROM doc.CellValue
             WHERE PeriodKey = 202601 AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]};
            COMMIT TRANSACTION;
            """;
        // A lock the generation holds and the step needs fails the step with 1222 (lock request time out), not a slow pass.
        await step.ExecuteNonQueryAsync();

        await tran.RollbackAsync();
    }

    // ── fixture helpers ─────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>String, Int, Decimal, Bool, Date, Formula, Calculated and 12 month Decimal columns (+ month Calculated).</summary>
    private static List<Col> MixedColumns(bool withMonthCalc)
    {
        var list = new List<Col>
        {
            new("C0", CellDataType.String), new("C1", CellDataType.Int), new("C2", CellDataType.Decimal),
            new("C3", CellDataType.Bool), new("C4", CellDataType.Date), new("C6", CellDataType.Formula),
            new("C8", CellDataType.Calculated),
        };
        for (byte m = 1; m <= 12; m++)
        {
            list.Add(new Col($"V_M{m:00}", CellDataType.Decimal, m));
        }

        if (withMonthCalc)
        {
            for (byte m = 1; m <= 3; m++)
            {
                list.Add(new Col($"K_M{m:00}", CellDataType.Calculated, m));
                list.Add(new Col($"G_M{m:00}", CellDataType.Formula, m));
            }
        }

        return list;
    }

    /// <summary>
    /// One template; each entry is a published version with one sheet SH and one table TB (same codes in every version: one
    /// stable group). <paramref name="extraYearTable"/> - also a PerPeriodInstance table YT in every version (year-scoped in
    /// the year layout).
    /// </summary>
    private async Task<Built> CreateTemplateAsync(
        string prefix, List<(TemplateLayout Layout, TableLayoutKind Table, List<Col> Columns)> versions, bool extraYearTable = false)
    {
        await using var db = _sql.CreateContext();
        var code = prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var template = new Template(EcrCode.Create(code), Text(code), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();

        var versionIds = new List<int>();
        var tableIds = new List<int>();
        var n = 0;
        foreach (var (layout, tableLayout, columns) in versions)
        {
            n++;
            var version = new TemplateVersion(template.Id, $"{n}.0", 1, Now);
            version.SetLayout(layout);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();

            var sheet = new SheetDef(version.Id, EcrCode.Create("SH"), Text("Sheet"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();

            var tables = new List<(TableDef Table, List<Col> Columns)> { (new TableDef(sheet.Id, EcrCode.Create("TB"), Text("Table"), 1, tableLayout, TableRowMode.Fixed), columns) };
            if (extraYearTable)
            {
                tables.Add((new TableDef(sheet.Id, EcrCode.Create("YT"), Text("Year"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed),
                    [new Col("Y1", CellDataType.Decimal), new Col("Y2", CellDataType.String)]));
            }

            foreach (var (table, cols) in tables)
            {
                db.TableDefs.Add(table);
                await db.SaveChangesAsync();
                tableIds.Add(table.Id);
                var ordinal = 0;
                foreach (var col in cols)
                {
                    var column = new ColumnDef(table.Id, EcrCode.Create(col.Code), Text(col.Code), ++ordinal, col.Type);
                    if (col.Month is { } month)
                    {
                        column.SetMonth(true, month);
                    }

                    db.ColumnDefs.Add(column);
                }

                await db.SaveChangesAsync();
            }

            version.Publish(publishedByUserId: 1, Now);
            await db.SaveChangesAsync();
            versionIds.Add(version.Id);
        }

        return new Built(template.Id, code, versionIds, tableIds);
    }

    private static LocalizedText Text(string en) => new(new Dictionary<string, string> { ["en"] = en });

    /// <summary>An active calculation binding of column <paramref name="code"/> of a table (methodology created here).</summary>
    private async Task BindAsync(int tableDefId, string code, string matchJson)
    {
        await using var db = _sql.CreateContext();
        var methodology = new Methodology(EcrCode.Create("BM" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()), Text("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var column = await db.ColumnDefs.SingleAsync(c => c.TableDefId == tableDefId && c.Code == code);
        db.CalculationBindings.Add(new CalculationBinding(tableDefId, column.Id, methodology.Id, "OUT", matchJson));
        await db.SaveChangesAsync();
    }

    private async Task PublishAsync(int templateVersionId)
    {
        await using var db = _sql.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == templateVersionId);
        version.Publish(publishedByUserId: 1, Now);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Installs the golden procedure (main 1b6a4a22f). Its line ends follow the deployed procedure: the view text carries the
    /// procedure's own literals, so a different line end would be a false difference.
    /// </summary>
    private async Task InstallGoldenAsync()
    {
        var script = await File.ReadAllTextAsync(Path.Combine(
            AppContext.BaseDirectory, "Reporting", "Golden", "usp_GenerateTemplateViews.main-1b6a4a22f.sql"));
        var deployed = await ScalarAsync("SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.usp_GenerateTemplateViews'))") as string ?? "";
        script = script.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (deployed.Contains("\r\n", StringComparison.Ordinal))
        {
            script = script.Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        await ExecAsync(script);
    }

    private sealed record Snapshot(Dictionary<string, string> Views, List<string> Slots);

    /// <summary>Definitions (<c>sys.sql_modules</c>) of the rpt views with the given name prefixes and their slot-map rows.</summary>
    private async Task<Snapshot> SnapshotAsync(IEnumerable<string> prefixes)
    {
        var views = new Dictionary<string, string>(StringComparer.Ordinal);
        var slots = new List<string>();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var prefix in prefixes)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT o.name, m.definition FROM sys.sql_modules AS m JOIN sys.objects AS o ON o.object_id = m.object_id
                 WHERE o.schema_id = SCHEMA_ID(N'rpt') AND o.type = 'V' AND LEFT(o.name, LEN(@p)) = @p;
                SELECT CONCAT(ViewName, N'|', ColumnDefId, N'|', Slot, N'|', Mo, N'|', Scope) FROM rpt.ViewSlot
                 WHERE LEFT(ViewName, LEN(@p)) = @p ORDER BY ViewName, ColumnDefId, Slot, Scope;
                """;
            command.Parameters.AddWithValue("@p", prefix);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                views[reader.GetString(0)] = reader.GetString(1);
            }

            await reader.NextResultAsync();
            while (await reader.ReadAsync())
            {
                slots.Add(reader.GetString(0));
            }
        }

        return new Snapshot(views, slots);
    }

    private async Task<List<string>> ViewsAsync(string prefix)
        => (await SnapshotAsync([prefix])).Views.Keys.Order(StringComparer.Ordinal).ToList();

    private async Task<List<DateTime>> ModifyDatesAsync(IEnumerable<string> views)
    {
        var result = new List<DateTime>();
        foreach (var view in views)
        {
            result.Add((DateTime)(await ScalarAsync(
                $"SELECT modify_date FROM sys.objects WHERE object_id = OBJECT_ID(N'rpt.' + QUOTENAME(N'{view}'))"))!);
        }

        return result;
    }

    /// <summary>The "all templates, only if changed" run of both procedures (as ReportViewsJob at start-up).</summary>
    private async Task<(List<string> Template, List<(string View, string Action)> Stable)> RunAllAsync()
    {
        var template = await ActionsAsync("EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = NULL, @OnlyIfChanged = 1", 2);
        var stable = new List<(string, string)>();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = "EXEC rpt.usp_GenerateStableViews @TemplateVersionId = NULL, @OnlyIfChanged = 1";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            stable.Add((reader.GetString(0), reader.GetString(1)));
        }

        return (template, stable);
    }

    private async Task<List<string>> ActionsAsync(string text, int actionColumn)
    {
        var result = new List<string>();
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(actionColumn));
        }

        return result;
    }

    /// <summary>Statements executed by <paramref name="text"/>: one showplan result set per statement under STATISTICS XML.</summary>
    private async Task<int> StatementCountAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = "SET STATISTICS XML ON; " + text + "; SET STATISTICS XML OFF;";
        var count = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            if (reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }

            while (await reader.ReadAsync())
            {
            }
        }
        while (await reader.NextResultAsync());

        return count;
    }

    private async Task ExecAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }
}
