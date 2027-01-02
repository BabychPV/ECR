// tests/Ecr.Application.Tests/Documents/GetCalculationIssuesHandlerTests.cs
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// AN-69: <c>GET /documents/{id}/calculation-issues</c> — право <c>Document.View</c>, невидимий документ — 404,
/// рядки схованих таблиць у відповіді відсутні, копія аркуша передається сховищу як є.
/// </summary>
/// <remarks>
/// Мутація: прибрати фільтр <c>CanReadTable</c> у <see cref="GetCalculationIssuesHandler"/> — червоніє тест схованої
/// таблиці; прибрати <c>RequireVisibleAsync</c> — тест 404.
/// </remarks>
public sealed class GetCalculationIssuesHandlerTests
{
    private const long Document = 900;
    private const int Period = 202601;
    private static readonly DateTime Detected = new(2026, 11, 3, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядки_схованої_таблиці_у_відповіді_відсутні()
    {
        var (handler, _) = Arrange(deny: true, visibleDocument: true);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        var item = Assert.Single(result.Items);
        Assert.Equal("T1", item.TableCode);
        Assert.Equal(3, item.RowNumber);
        Assert.Equal("NoMatchingRule", item.Kind);
        Assert.Equal("M1", item.MethodologyCode);
        Assert.Equal(Detected, item.DetectedAt);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_обмежень_віддаються_рядки_обох_таблиць()
    {
        var (handler, _) = Arrange(deny: false, visibleDocument: true);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Equal(["T1", "T2"], result.Items.Select(i => i.TableCode).Order().ToList());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Невидимий_документ_дає_404_і_сховище_не_читається()
    {
        var (handler, issues) = Arrange(deny: false, visibleDocument: false);

        await Assert.ThrowsAsync<NotFoundException>(
            () => handler.HandleAsync(Document, Period, null, CancellationToken.None));

        await issues.DidNotReceiveWithAnyArgs().ListAsync(default, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Копія_аркуша_передається_сховищу_і_повертається_у_відповіді()
    {
        var (handler, issues) = Arrange(deny: false, visibleDocument: true, copyId: 77);

        var result = await handler.HandleAsync(Document, Period, 77, CancellationToken.None);

        await issues.Received(1).ListAsync(Document, Period, 77, Arg.Any<CancellationToken>());
        Assert.All(result.Items, i => Assert.Equal(77, i.SheetCopyId));
    }

    /// <summary>F400: a note is no problem: it goes apart from the items, and only for a table the reader sees.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "F400-1")]
    public async Task Notes_about_hidden_owners_go_apart_from_the_problems()
    {
        var (handler, _) = Arrange(
            deny: true,
            visibleDocument: true,
            extra: table =>
            [
                new CalculationIssueRow(table, "T1", null, 5, "R5", ICalculationIssueStore.RegistryNote, "M1", Detected, StepCode: "Ended", AffectedCount: 3),
            ],
            ofHidden: table =>
            [
                new CalculationIssueRow(table, "T2", null, 5, "R5", ICalculationIssueStore.RegistryNote, "M1", Detected, StepCode: "Draft", AffectedCount: 1),
            ]);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.DoesNotContain(result.Items, i => i.Kind == ICalculationIssueStore.RegistryNote);
        Assert.Equal([new RegistryNoteDto(Period, "Ended", "T1", null, 3)], result.Notes!);
    }

    /// <remarks>
    /// B66: StepError несе перший невдалий крок, код і кількість кроків; RowInactive — кількість відсіяних рядків таблиці.
    /// Мутація: не передати <c>r.StepCode</c>/<c>r.AffectedCount</c> у DTO в <c>GetCalculationIssuesHandler.PeriodAsync</c> —
    /// тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task StepError_і_RowInactive_віддають_крок_код_і_кількість()
    {
        var (handler, _) = Arrange(
            deny: false,
            visibleDocument: true,
            extra: table =>
            [
                new CalculationIssueRow(table, "T1", null, 5, "R5", ICalculationIssueStore.StepError, "M1", Detected,
                    StepCode: "Total", ErrorCode: "#VALUE", AffectedCount: 3),
                new CalculationIssueRow(table, "T1", null, 7, "R7", ICalculationIssueStore.RowInactive, "M1", Detected,
                    AffectedCount: 42),
            ]);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        var step = Assert.Single(result.Items, i => i.Kind == ICalculationIssueStore.StepError);
        Assert.Equal(("Total", "#VALUE", (int?)3, 5), (step.StepCode, step.ErrorCode, step.AffectedCount, step.RowNumber));
        Assert.Null(step.CurrentValues);
        var inactive = Assert.Single(result.Items, i => i.Kind == ICalculationIssueStore.RowInactive);
        Assert.Equal(42, inactive.AffectedCount);
        Assert.Null(inactive.StepCode);
        Assert.Null(Assert.Single(result.Items, i => i.Kind == "NoMatchingRule" && i.TableCode == "T1").AffectedCount);
    }

    /// <remarks>
    /// ✎ D-565: StepError каже, чи ПРОГІН проблеми записав кроки її методології — з факту прогону (<c>traceSteps</c> у
    /// <c>ModulesProfileJson</c>), а не з поточного прапора; прогін до D-565 (факту немає) — «записано» (кроки писались за
    /// <c>TraceLevel</c>); інші види — без стану. ⛔ Мутації: читати факт навпаки чи віддавати стан і не-StepError — червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Decision", "D-565")]
    public async Task D565_StepError_несе_факт_прогону_чи_записано_кроки_методології()
    {
        var traces = Substitute.For<ICalculationTraceReader>();
        traces.ReadRunProfilesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string?>
              {
                  [100] = """{"modules":[],"traceSteps":{"recorded":[41],"notRecorded":[42]}}""",
                  [200] = """{"modules":[]}""",
              });
        var (handler, _) = Arrange(
            deny: false,
            visibleDocument: true,
            extra: table =>
            [
                new CalculationIssueRow(table, "T1", null, 5, "R5", ICalculationIssueStore.StepError, "M41", Detected,
                    MethodologyId: 41, StepCode: "Y", ErrorCode: "#N/A", AffectedCount: 1, CalculationRunId: 100),
                new CalculationIssueRow(table, "T1", null, 6, "R6", ICalculationIssueStore.StepError, "M42", Detected,
                    MethodologyId: 42, StepCode: "Y", ErrorCode: "#N/A", AffectedCount: 1, CalculationRunId: 100),
                new CalculationIssueRow(table, "T1", null, 7, "R7", ICalculationIssueStore.StepError, "M43", Detected,
                    MethodologyId: 43, StepCode: "Y", ErrorCode: "#N/A", AffectedCount: 1, CalculationRunId: 200),
            ],
            traces: traces);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Equal("Recorded", Assert.Single(result.Items, i => i.RowKey == "R5").TraceSteps);
        var off = Assert.Single(result.Items, i => i.RowKey == "R6");
        Assert.Equal(("NotRecorded", (int?)42), (off.TraceSteps, off.MethodologyId));
        Assert.Equal("Recorded", Assert.Single(result.Items, i => i.RowKey == "R7").TraceSteps);
        Assert.Null(Assert.Single(result.Items, i => i.Kind == "NoMatchingRule" && i.TableCode == "T1").TraceSteps);
    }

    /// <summary>The held column is named; a column that no longer exists brings no entry.</summary>
    [Fact]
    public async Task A_held_result_of_the_year_names_its_column()
    {
        var (handler, _) = Arrange(
            deny: false,
            visibleDocument: true,
            ofColumn: (table, column) =>
            [
                Held(table, "R1", "Z1") with
                {
                    HeldColumn = new CalculationIssueColumn(column, "Z1", new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "Total" })),
                },
                Held(table, "R2", "GONE"),
            ]);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        var item = Assert.Single(result.Items, i => i.Kind == ICalculationIssueStore.YearResultHeld);
        Assert.Equal("Z1", Assert.Single(item.Columns!).Code);
        Assert.Equal(("001000000000", (int?)2), (item.ErrorCode, item.AffectedCount));

        static CalculationIssueRow Held(int table, string row, string column)
            => new(table, "T1", null, 0, row, ICalculationIssueStore.YearResultHeld, "M1", Detected,
                StepCode: column, ErrorCode: "001000000000", AffectedCount: 2);
    }

    private static CalculationIssueRow Composition(int table, string entry, string? sum, int count = 1, int minutes = 0)
        => new(table, "T", null, 1, "R1", ICalculationIssueStore.CompositionSum, "M1", Detected.AddMinutes(minutes),
            StepCode: entry, ErrorCode: sum, AffectedCount: count);

    [Fact]
    public async Task Wrong_composition_is_one_entry_of_the_month_with_its_name()
    {
        var store = Substitute.For<IGasCompositionStore>();
        store.ListCaseNamesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns([new GasCaseName(11, "Stream 4", "Case A", new DateOnly(2026, 1, 1))]);
        var (handler, _) = Arrange(
            deny: false, visibleDocument: true, compositions: store, seesCompositions: true,
            extra: t => [Composition(t, "11", "95"), Composition(t, "*", null, 2)],
            ofHidden: t => [Composition(t, "11", "96", minutes: 5), Composition(t, "*", null, 5)]);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.DoesNotContain(result.Items, i => i.Kind == ICalculationIssueStore.CompositionSum);
        Assert.Equal(
            [
                new CompositionIssueDto(Period, 11, 96m, 1, "Stream 4", "Case A", new DateOnly(2026, 1, 1)),
                new CompositionIssueDto(Period, null, null, 5),
            ],
            result.Compositions!);
        await store.Received(1).ListCaseNamesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_the_right_to_see_compositions_no_name_is_read()
    {
        var store = Substitute.For<IGasCompositionStore>();
        var (handler, _) = Arrange(
            deny: false, visibleDocument: true, compositions: store, extra: t => [Composition(t, "11", "95")]);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Equal([new CompositionIssueDto(Period, 11, 95m, 1)], result.Compositions!);
        await store.DidNotReceiveWithAnyArgs().ListCaseNamesAsync(default!, default);
    }

    [Fact]
    public async Task Composition_read_only_by_a_hidden_table_is_not_told()
    {
        var (handler, _) = Arrange(deny: true, visibleDocument: true, ofHidden: t => [Composition(t, "11", "95")]);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        Assert.Null(result.Compositions);
    }

    private static (GetCalculationIssuesHandler Handler, ICalculationIssueStore Issues) Arrange(
        bool deny, bool visibleDocument, long? copyId = null, Func<int, CalculationIssueRow[]>? extra = null,
        ICalculationTraceReader? traces = null, Func<int, int, CalculationIssueRow[]>? ofColumn = null,
        IGasCompositionStore? compositions = null, bool seesCompositions = false, Func<int, CalculationIssueRow[]>? ofHidden = null)
    {
        var template = new TemplateBuilder();
        var visibleSheet = template.Sheet("S1");
        var visibleTable = template.Table(visibleSheet, "T1");
        var hiddenSheet = template.Sheet("S2");
        var hiddenTable = template.Table(hiddenSheet, "T2");
        var column = template.Column(visibleTable, "Z1");
        var snapshot = template.Build();

        var builder = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (seesCompositions)
        {
            builder.Permission(GasCompositionPermissions.View);
        }

        if (deny)
        {
            builder.Deny(ResourceKind.Sheet, hiddenSheet.Id);
        }

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(visibleDocument ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.DocumentSubmitted));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));

        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Document, Period, copyId, Arg.Any<CancellationToken>())
              .Returns(
              [
                  new CalculationIssueRow(visibleTable.Id, "T1", copyId, 3, "R3", "NoMatchingRule", "M1", Detected),
                  new CalculationIssueRow(hiddenTable.Id, "T2", copyId, 1, "R1", "NoMatchingRule", "M2", Detected),
                  .. extra?.Invoke(visibleTable.Id) ?? [],
                  .. ofColumn?.Invoke(visibleTable.Id, column.Id) ?? [],
                  .. ofHidden?.Invoke(hiddenTable.Id) ?? [],
              ]);

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        return (new GetCalculationIssuesHandler(issues, access, user, traces: traces, compositions: compositions), issues);
    }
}
