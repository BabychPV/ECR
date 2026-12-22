// tests/Ecr.Application.Tests/Documents/GetCalculationIssuesYearRowKeysTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// Year Issues panel (<c>calculation-issues?year=true</c>): the row keys are read only for the rule issues, and the WHOLE answer of
/// the endpoint is the same as with the reference path that reads the keys of whole periods.
/// </summary>
/// <remarks>
/// The risk this class guards: an issue whose row key is no longer read would silently lose its reason or its row. The reference path
/// is <c>ReadWholePeriodRows</c> (the behaviour before the fix); both paths run on the same synthetic world: year layout (months in
/// columns, owner month = anchor) and monthly layout; an original sheet and a sheet copy; a row that exists only in the anchor month;
/// a row that exists only in one non-anchor month; deleted rows; issues without a row key; issues of kinds without a rule reason.
/// Mutation (local, not committed): the handler asks only the keys of the viewing month (not of every month) - the owner-month
/// lookups lose their keys and <see cref="Whole_answer_is_identical_to_the_whole_period_read"/> turns red.
/// </remarks>
public sealed class GetCalculationIssuesYearRowKeysTests
{
    private const long Document = 96;
    private const long CopyId = 77;
    private const int Jan = 202601;
    private const int Feb = 202602;
    private const int Mar = 202603;
    private const int MethodologyId = 2;
    private static readonly DateTime Now = new(2026, 11, 12, 16, 0, 0, DateTimeKind.Utc);

    public static TheoryData<bool, bool> Cases => new()
    {
        { true, false },
        { true, true },
        { false, false },
        { false, true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task Whole_answer_is_identical_to_the_whole_period_read(bool yearLayout, bool sheetCopy)
    {
        var reference = new World(yearLayout);
        var fixedPath = new World(yearLayout);
        long? copy = sheetCopy ? CopyId : null;
        var view = yearLayout ? Jan : Feb;

        var before = await reference.Handler(wholePeriods: true).HandleAsync(Document, view, copy, CancellationToken.None, year: true);
        var after = await fixedPath.Handler(wholePeriods: false).HandleAsync(Document, view, copy, CancellationToken.None, year: true);

        Assert.Equal(Serialize(before), Serialize(after));

        // The comparison is not empty: reasons (the columns still to fill) exist, and the rows that cannot be resolved stay without a reason in both answers.
        Assert.NotEmpty(after.Items);
        if (yearLayout)
        {
            Assert.Contains(after.Items, i => i.Columns is not null);
            // The rule code and the columns to fill are what users read: both are compared above and must exist.
            Assert.Contains(after.Items, i => i.RuleCode is not null);
            Assert.Contains(after.Items, i => i.MonthNumber == 2 && i.RuleCode is not null);
            Assert.Contains(after.Items, i => i.MonthNumber == 3 && i.RuleCode is not null);
            if (!sheetCopy)
            {
                Assert.Contains(after.Items, i => i is { RowKey: World.OnlyAnchor, MonthNumber: 1, RuleCode: not null });
                Assert.Contains(after.Items, i => i is { RowKey: World.OnlyAnchor, MonthNumber: 2, RuleCode: null });
                Assert.Contains(after.Items, i => i.Columns is null && i.Kind == ICalculationIssueStore.CategoryRuleRejected);
                // The row that exists only in the anchor month: resolved in the anchor, not in February.
                Assert.Contains(after.Items, i => i is { RowKey: World.OnlyAnchor, MonthNumber: 1, Columns: not null });
                Assert.Contains(after.Items, i => i is { RowKey: World.OnlyAnchor, MonthNumber: 2, Columns: null });
            }
        }

        // Year layout: the reference path reads whole periods; the fixed path asks only the keyed read, never the whole-period read.
        // Monthly layout: the year flag falls back to the one-month answer, which reads no year batch in either path.
        if (yearLayout)
        {
            await reference.Rows.Received().GetRowIdsOfPeriodsAsync(
                Arg.Any<IReadOnlyDictionary<int, IReadOnlyList<long>>>(), Arg.Any<CancellationToken>());
            await fixedPath.Rows.DidNotReceive().GetRowIdsOfPeriodsAsync(
                Arg.Any<IReadOnlyDictionary<int, IReadOnlyList<long>>>(), Arg.Any<CancellationToken>());
            await fixedPath.Rows.Received(1).GetRowIdsOfKeysAsync(
                Arg.Any<IReadOnlyDictionary<int, IReadOnlyList<long>>>(), Arg.Any<IReadOnlyCollection<RowKeyWant>>(),
                Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task Only_keys_of_rule_issues_are_asked_and_rows_without_issues_are_never_named()
    {
        var world = new World(yearLayout: true);

        _ = await world.Handler(wholePeriods: false).HandleAsync(Document, Jan, null, CancellationToken.None, year: true);

        var wanted = Assert.Single(world.WantedCalls);
        var issueKeys = world.Issues.Values.SelectMany(v => v).Where(i => i.Kind is ICalculationIssueStore.CategoryRuleRejected
            or ICalculationIssueStore.MissingInputs).Select(i => i.RowKey).ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(wanted);
        Assert.All(wanted, w => Assert.Contains(w.RowKey, issueKeys));
        Assert.DoesNotContain(wanted, w => w.RowKey.StartsWith("NOISE", StringComparison.Ordinal));

        // The stepped issue of a kind without a rule reason does not add its key.
        Assert.DoesNotContain(wanted, w => w.RowKey == World.StepOnly);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task No_rule_issue_means_no_row_is_read()
    {
        var world = new World(yearLayout: true);
        var handler = world.Handler(wholePeriods: false);
        foreach (var month in world.Issues.Keys.ToList())
        {
            world.Issues[month] = [.. world.Issues[month].Where(i => i.Kind == ICalculationIssueStore.StepError)];
        }

        var answer = await handler.HandleAsync(Document, Jan, null, CancellationToken.None, year: true);

        Assert.NotEmpty(answer.Items);
        await world.Rows.DidNotReceiveWithAnyArgs().GetRowIdsOfKeysAsync(default!, default!, default);
        await world.Rows.DidNotReceiveWithAnyArgs().GetRowIdsOfPeriodsAsync(default!, default);
        await world.Rows.DidNotReceiveWithAnyArgs().GetRowIdsBatchAsync(default!, default, default);
    }

    /// <summary>
    /// Nothing is kept between requests: an issue fixed by a recalculation between two calls is gone from the second answer, and the
    /// second call reads the rows again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "perf-issues-year-panel-1s")]
    public async Task Recalculation_between_two_calls_is_visible_in_the_second_answer()
    {
        var world = new World(yearLayout: true);
        var handler = world.Handler(wholePeriods: false);

        var first = await handler.HandleAsync(Document, Jan, null, CancellationToken.None, year: true);
        Assert.Contains(first.Items, i => i.RowKey == "A" && i.MonthNumber == 2 && i.Columns is not null);

        // The recalculation closes the issues of row A in every month.
        foreach (var month in world.Issues.Keys.ToList())
        {
            world.Issues[month] = [.. world.Issues[month].Where(i => i.RowKey != "A")];
        }

        var second = await handler.HandleAsync(Document, Jan, null, CancellationToken.None, year: true);

        Assert.DoesNotContain(second.Items, i => i.RowKey == "A");
        Assert.Equal(2, world.WantedCalls.Count);
        Assert.DoesNotContain(world.WantedCalls[1], w => w.RowKey == "A");
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value);

    private sealed record LiveRow(string Key, long Id, bool Deleted = false);

    private sealed class World
    {
        public const string OnlyAnchor = "ONLY-ANCHOR";
        public const string OnlyMarch = "ONLY-MARCH";
        public const string StepOnly = "STEP-ONLY";

        private readonly bool yearLayout;

        public World(bool yearLayout)
        {
            this.yearLayout = yearLayout;
        }

        public ICellStore Cells { get; } = Substitute.For<ICellStore>();

        public IRowStore Rows { get; } = Substitute.For<IRowStore>();

        public IMonthColumnRouter Router { get; } = Substitute.For<IMonthColumnRouter>();

        public List<IReadOnlyCollection<RowKeyWant>> WantedCalls { get; } = [];

        /// <summary>Issues per month of the original sheet; copy issues are built from the same shapes.</summary>
        public Dictionary<int, List<CalculationIssueRow>> Issues { get; } = [];

        public GetCalculationIssuesHandler Handler(bool wholePeriods)
        {
            var template = new TemplateBuilder { TemplateVersionId = 9 };
            var sheet = template.Sheet("S03_STATIONARY_EQUIPMENT");
            var layout = yearLayout ? TableLayoutKind.MonthsInColumns : TableLayoutKind.PerPeriodInstance;
            var table = template.Table(sheet, "T3_00", TableRowMode.Dynamic, layout);
            var status = template.Column(table, "Land_Status", CellDataType.String);
            var fuel = template.Column(table, "Land_TypeFuel", CellDataType.String);
            var power = template.Column(table, "Land_Power");
            var overhauledRef = template.Column(table, "Land_OverhauledEnginesRef", CellDataType.String);
            var overhauled = template.Column(table, "Land_OverhauledEngines", CellDataType.String);
            template.Formula(table, "REGFIELD([Land_OverhauledEnginesRef], 'NAME')", column: overhauled);
            var snapshot = template.Build();
            var tableDef = snapshot.Sheets.SelectMany(s => s.Tables).Single(t => t.Id == table.Id);

            var builder = new AccessBuilder { UserId = 9 }
                .Permission(GetCalculationIssuesHandler.Permission)
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
            var access = Substitute.For<IAccessDecisionService>();
            access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
            access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
            access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int?>(), Arg.Any<CancellationToken>())
                  .Returns(EditDecision.Allow());
            access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
                  .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));

            // Instances: originals 5001..5003 and copies 6001..6003 (Jan, Feb, Mar); the live rows of each one.
            int[] months = [Jan, Feb, Mar];
            var instances = new List<(long Id, int Period, long? Copy, List<LiveRow> Rows)>();
            List<LiveRow> Noise(long start) => [.. Enumerable.Range(0, 40).Select(i => new LiveRow($"NOISE{i}", start + i))];
            instances.Add((5001, Jan, null, [new("A", 101), new("B", 102), new(OnlyAnchor, 103), .. Noise(1000)]));
            instances.Add((5002, Feb, null, [new("A", 201), new("B", 202), new("DEL", 203, Deleted: true), .. Noise(2000)]));
            instances.Add((5003, Mar, null, [new("A", 301), new("B", 302), new(OnlyMarch, 303), new("DEL", 304, Deleted: true), .. Noise(3000)]));
            instances.Add((6001, Jan, CopyId, [new("A", 111), new("B", 112)]));
            instances.Add((6002, Feb, CopyId, [new("A", 211), new("B", 212)]));
            instances.Add((6003, Mar, CopyId, [new("A", 311), new("B", 312)]));

            var rule = ICalculationIssueStore.CategoryRuleRejected;
            CalculationIssueRow Issue(long? copy, string key, string kind, int number)
                => new(table.Id, "T3_00", copy, number, key, kind, "ECW_C05_01", Now, kind is ICalculationIssueStore.StepError ? null : MethodologyId);
            Issues[Jan] = [Issue(null, OnlyAnchor, rule, 3), Issue(null, "A", rule, 1)];
            Issues[Feb] =
            [
                Issue(null, "A", rule, 1), Issue(null, "B", ICalculationIssueStore.MissingInputs, 2), Issue(null, OnlyAnchor, rule, 3),
                Issue(null, "DEL", rule, 4), Issue(null, string.Empty, rule, 5), Issue(null, StepOnly, ICalculationIssueStore.StepError, 6),
            ];
            Issues[Mar] = [Issue(null, "A", rule, 1), Issue(null, OnlyMarch, rule, 2), Issue(null, "DEL", rule, 3)];

            var issues = Substitute.For<ICalculationIssueStore>();
            issues.ListForPeriodsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
                  .Returns(call =>
                  {
                      var copy = call.ArgAt<long?>(2);
                      return (IReadOnlyDictionary<int, IReadOnlyList<CalculationIssueRow>>)call.ArgAt<IReadOnlyCollection<int>>(1)
                          .Distinct()
                          .ToDictionary(
                              m => m,
                              m => (IReadOnlyList<CalculationIssueRow>)(copy is null
                                  ? [.. Issues.GetValueOrDefault(m) ?? []]
                                  : m == Feb ? [Issue(copy, "A", rule, 1)] : m == Mar ? [Issue(copy, "B", rule, 2)] : []));
                  });
            issues.ListAsync(Document, Arg.Any<int>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
                  .Returns(call =>
                  {
                      var m = call.ArgAt<int>(1);
                      var copy = call.ArgAt<long?>(2);
                      return (IReadOnlyList<CalculationIssueRow>)(copy is null
                          ? [.. Issues.GetValueOrDefault(m) ?? []]
                          : m == Feb ? [Issue(copy, "A", rule, 1)] : m == Mar ? [Issue(copy, "B", rule, 2)] : []);
                  });

            var user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(9);

            var version = new MethodologyVersion(MethodologyId, "V1", CalculationLevel.Configuration, 1, Now);
            typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(version, 2);
            var rules = new List<MethodologyRule>
            {
                version.AddRule(EcrCode.Create("R_C05_01_02"), $$"""{"{{fuel.Id}}":"38","{{status.Id}}":"1"}""", 20),
                version.AddRule(EcrCode.Create("R_C05_01_01"), $$"""{"{{fuel.Id}}":"36","{{status.Id}}":"1"}""", 10),
            };
            var formulas = new List<MethodologyFormula>
            {
                version.AddFormula(EcrCode.Create("ECW_Location"), "!ECW_RepairStatus + '_' + !ECW_Category", FormulaResultType.Text, null),
                version.AddFormula(
                    EcrCode.Create("ECW_RepairStatus"),
                    "if(@Land_OverhauledEngines = 'Not passed overhaul', 'Loc_BeforeMR', '')", FormulaResultType.Text, null),
                version.AddFormula(EcrCode.Create("ECW_Category"), "if(@Land_Power < 73.6, 'A', 'B')", FormulaResultType.Text, null),
            };
            version.Publish(publishedByUserId: 2, "test", new DateOnly(2024, 1, 1), testsPassed: true, Now);

            var methodologies = Substitute.For<IMethodologyStore>();
            methodologies.GetPublishedVersionsOfAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([version]);
            methodologies.GetRulesAsync(2, Arg.Any<CancellationToken>()).Returns(rules);
            methodologies.GetRulesOfVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                         .Returns(call => (IReadOnlyList<MethodologyRule>)[.. rules.Where(_ => call.ArgAt<IReadOnlyCollection<int>>(0).Contains(2))]);
            methodologies.GetFormulasAsync(2, Arg.Any<CancellationToken>()).Returns(formulas);
            methodologies.GetCategoryRuleAsync(2, Arg.Any<CancellationToken>()).Returns("!ECW_Location");
            methodologies.GetLibraryContentsAsync(2, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                         .Returns(Array.Empty<MethodologyLibraryContent>());

            var periods = Substitute.For<IPeriodStore>();
            PeriodBounds BoundsOf(int key) => new(new DateOnly(key / 100, key % 100, 1), new DateOnly(key / 100, key % 100, 28));
            periods.FindPeriodBoundsAsync(Document, Arg.Any<int>(), Arg.Any<CancellationToken>())
                   .Returns(call => BoundsOf(call.ArgAt<int>(1)));
            periods.FindPeriodBoundsOfPeriodsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                   .Returns(call => (IReadOnlyDictionary<int, PeriodBounds>)call.ArgAt<IReadOnlyCollection<int>>(1)
                       .Distinct().ToDictionary(k => k, BoundsOf));

            // Row storage, built from the world above.
            TableInstanceRef Ref(long id, int period, long? copy) => new(id, Document, table.Id, 9, period, copy);
            IReadOnlyList<TableInstanceRef> InstancesOf(int period)
                => [.. instances.Where(i => i.Period == period).OrderBy(i => i.Copy is null ? 0 : 1).ThenBy(i => i.Id).Select(i => Ref(i.Id, i.Period, i.Copy))];
            IReadOnlyDictionary<string, long> Live(long instanceId)
                => instances.Single(i => i.Id == instanceId).Rows.Where(r => !r.Deleted)
                    .ToDictionary(r => r.Key, r => r.Id, StringComparer.Ordinal);

            Rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(call => InstancesOf(call.ArgAt<PeriodKey>(1).Value));
            Rows.GetTableInstancesOfPeriodsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>)call.ArgAt<IReadOnlyCollection<int>>(1)
                    .Distinct().ToDictionary(k => k, InstancesOf));
            Rows.GetRowIdsAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(call => Live(call.ArgAt<long>(0)));
            Rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>)call.ArgAt<IReadOnlyList<long>>(0)
                    .ToDictionary(id => id, Live));
            Rows.GetRowIdsOfPeriodsAsync(Arg.Any<IReadOnlyDictionary<int, IReadOnlyList<long>>>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>)call
                    .ArgAt<IReadOnlyDictionary<int, IReadOnlyList<long>>>(0)
                    .ToDictionary(p => p.Key, p => (IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>)p.Value.ToDictionary(id => id, Live)));
            Rows.GetRowIdsOfKeysAsync(
                    Arg.Any<IReadOnlyDictionary<int, IReadOnlyList<long>>>(), Arg.Any<IReadOnlyCollection<RowKeyWant>>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var wanted = call.ArgAt<IReadOnlyCollection<RowKeyWant>>(1);
                    WantedCalls.Add([.. wanted]);
                    var byInstance = wanted.ToLookup(w => (w.PeriodKey, w.TableInstanceId), w => w.RowKey);
                    return (IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>)call
                        .ArgAt<IReadOnlyDictionary<int, IReadOnlyList<long>>>(0)
                        .ToDictionary(
                            p => p.Key,
                            p => (IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>)p.Value
                                .Select(id => (Id: id, Keys: byInstance[(p.Key, id)].ToHashSet(StringComparer.Ordinal)))
                                .Where(x => x.Keys.Count > 0)
                                .Select(x => (x.Id, Found: (IReadOnlyDictionary<string, long>)Live(x.Id)
                                    .Where(r => x.Keys.Contains(r.Key)).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal)))
                                .Where(x => x.Found.Count > 0)
                                .ToDictionary(x => x.Id, x => x.Found));
                });
            Rows.GetTableInstancesOfTableInYearAsync(Document, table.Id, 2026, Arg.Any<CancellationToken>())
                .Returns(_ => (IReadOnlyList<TableInstanceRef>)[.. instances.Where(i => i.Copy is null).OrderBy(i => i.Period).Select(i => Ref(i.Id, i.Period, null))]);
            Rows.GetTableInstancesOfTablesInYearAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), 2026, Arg.Any<CancellationToken>())
                .Returns(_ => (IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>)new Dictionary<int, IReadOnlyList<TableInstanceRef>>
                {
                    [table.Id] = [.. instances.Where(i => i.Copy is null).OrderBy(i => i.Period).Select(i => Ref(i.Id, i.Period, null))],
                });

            // Cells: the anchor holds the entered values; the physical cells of the other months are stale.
            var values = new Dictionary<CellAddress, CellValueData>();
            void Put(int period, long row, int columnId, string? text = null, decimal? number = null)
                => values[new CellAddress(new PeriodKey(period), row, columnId)] = new CellValueData { ValueString = text, ValueNumeric = number };
            foreach (var (period, row, hasPower) in new[] { (Jan, 101L, true), (Jan, 102L, false), (Jan, 103L, true) })
            {
                Put(period, row, status.Id, "1");
                Put(period, row, fuel.Id, "36");
                if (hasPower)
                {
                    Put(period, row, power.Id, number: 22m);
                }
            }

            foreach (var row in new[] { 201L, 202L, 301L, 302L, 303L })
            {
                var period = row < 300 ? Feb : Mar;
                Put(period, row, status.Id, "1");
                Put(period, row, fuel.Id, row == 303 ? "36" : "38");
            }

            foreach (var row in new[] { 211L, 311L, 312L })
            {
                Put(row < 300 ? Feb : Mar, row, status.Id, "1");
                Put(row < 300 ? Feb : Mar, row, fuel.Id, row == 312 ? "38" : "36");
            }

            IReadOnlyDictionary<CellAddress, CellValueData> ReadCells(IReadOnlyCollection<CellAddress> addresses)
                => addresses.Where(values.ContainsKey).Distinct().ToDictionary(a => a, a => values[a]);
            Cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
                 .Returns(call => ReadCells(call.ArgAt<IReadOnlyCollection<CellAddress>>(0)));
            Cells.ReadCellsOfPeriodsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
                 .Returns(call => ReadCells(call.ArgAt<IReadOnlyCollection<CellAddress>>(0)));
            Cells.ReadSliceAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                 .Returns(call =>
                 {
                     var instance = instances.Single(i => i.Id == call.ArgAt<long>(0));
                     var rowIds = instance.Rows.Select(r => r.Id).ToHashSet();
                     return (IReadOnlyList<CellRecord>)[.. values
                         .Where(v => v.Key.PeriodKey == call.ArgAt<PeriodKey>(1) && rowIds.Contains(v.Key.TableRowId))
                         .Select(v => new CellRecord(v.Key, table.Id, v.Value))];
                 });

            // Router: year layout routes the not-owned columns of February and March to the anchor month.
            Router.Enabled.Returns(yearLayout);
            Router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
            Router.RoutesComputedVersion(9).Returns(yearLayout);
            var routed = new MonthRoutingDocument(Document, AccessBuilder.ProjectId, 9);
            Router.GetDocumentAsync(Document, Arg.Any<CancellationToken>()).Returns(routed);
            Router.GetDocumentAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(routed);
            Router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2026, Arg.Any<CancellationToken>())
                  .Returns((IReadOnlyList<int>)[Jan, Feb, Mar]);
            Router.ForeignColumnsAsync(Arg.Any<MonthRoutingDocument>(), Arg.Any<TableDef>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                  .Returns(call => call.ArgAt<PeriodKey>(2).Value == Jan
                      ? (IReadOnlyList<ForeignColumn>)[]
                      : [.. new[] { status.Id, fuel.Id, power.Id, overhauledRef.Id }
                          .Select(id => new ForeignColumn(tableDef.Columns.Single(c => c.Id == id), new PeriodKey(Jan)))]);

            var metadata = Substitute.For<IMetadataCache>();
            metadata.GetAsync(9, Arg.Any<CancellationToken>()).Returns(snapshot);

            return new GetCalculationIssuesHandler(
                issues, access, user, Rows, Cells, metadata, periods, methodologies,
                columnMapper: null, formulaEngine: new RealFormulaEngine(), monthRouter: Router)
            {
                ReadWholePeriodRows = wholePeriods,
            };
        }
    }
}
