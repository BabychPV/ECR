using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Application.Validation;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The saved check of February says that a number of January is out of date. January stands on the former version of the template, where the sheet had another
/// name: the month is named by what the sheet was there.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "fx-old-number-of-other-month")]
public sealed class OldMonthsOfTwoVersionsTests
{
    private const long DocumentId = 42;
    private const int UserId = 9;
    private const int TemplateId = 3;
    private const int January = 202601;
    private const int February = 202602;
    private static readonly DateTime Ran = new(2026, 3, 4, 10, 0, 0, DateTimeKind.Utc);

    private readonly SheetDef _renamed;
    private readonly SheetDef _former;
    private readonly SheetDef _removed;
    private readonly TemplateVersionSnapshot _today;
    private readonly TemplateVersionSnapshot _all;
    private readonly IColumnPathMapper _paths = Substitute.For<IColumnPathMapper>();

    public OldMonthsOfTwoVersionsTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _renamed = newer.Sheet("NEW_NAME");
        var table = Table(newer, _renamed);
        table.AddValidationRule(new ValidationRule(
            table.Id, EcrCode.Create("R"), ValidationSeverity.Error, scope: 1, "[F_Total].[M01] + [F_Total].[M02] < 5",
            new LocalizedText(new Dictionary<string, string> { ["en"] = "R" })));
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 1000 };
        _former = older.Sheet("OLD_NAME");
        var formerTable = Table(older, _former);
        _removed = older.Sheet("REMOVED");
        older.Table(_removed, "X");
        _today = newer.Build() with { YearLayout = true };
        int[] one = [table.Id, formerTable.Id];
        _all = _today with
        {
            Sheets = [.. _today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(January, 1), new TimelineEntry(February, 2)],
            RenamedTables = one.ToDictionary(id => id, _ => (IReadOnlyList<int>)one),
            RenamedColumns = table.Columns.Zip(formerTable.Columns)
                .SelectMany(p => new[] { p.First.Id, p.Second.Id }.Select(id => (Id: id, Same: (IReadOnlyList<int>)[p.First.Id, p.Second.Id])))
                .ToDictionary(p => p.Id, p => p.Same),
        };
        _paths.TableLineageAsync(Arg.Any<IReadOnlyCollection<int>>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, IReadOnlyList<int>> { [table.Id] = [table.Id, formerTable.Id], [formerTable.Id] = [table.Id, formerTable.Id] });
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("REMOVED", true)]
    [InlineData("OLD_NAME", false)]
    public async Task The_month_is_named_by_the_sheet_it_had(string closed, bool named)
    {
        await using var services = Services(Person(closed));

        ExpectMonth(named, await ActivatorUtilities.CreateInstance<GetValidationResultHandler>(services)
            .HandleAsync(DocumentId, new PeriodKey(February), CancellationToken.None));
    }

    /// <summary>
    /// "Check" says the same. Without the search over the versions no month is named in a project that uses two of them: the case with the removed sheet is red
    /// when the handler does not pass it on.
    /// </summary>
    [Theory]
    [InlineData("REMOVED", true)]
    [InlineData("OLD_NAME", false)]
    public async Task The_check_names_it_by_the_same_rule(string closed, bool named)
    {
        await using var services = Services(Person(closed));

        ExpectMonth(named, await ActivatorUtilities.CreateInstance<ValidateDocumentHandler>(services)
            .HandleAsync(DocumentId, new PeriodKey(February), CancellationToken.None));
    }

    /// <summary>And so does the refusal of the submission, with the same case red without the search.</summary>
    [Theory]
    [InlineData("REMOVED", true)]
    [InlineData("OLD_NAME", false)]
    public async Task The_submission_names_it_by_the_same_rule(string closed, bool named)
    {
        await using var services = Services(Person(closed));
        var handler = ActivatorUtilities.CreateInstance<SubmitSheetHandler>(services);

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.HandleAsync(DocumentId, _renamed.Id, February, CancellationToken.None));

        ExpectMonth(named, [HiddenValidationIssues.FromSubmitRefusal(refusal)]);
    }

    /// <summary>The handlers take the search if the application has it, so its registration is a part of the rule.</summary>
    [Fact]
    public void The_application_has_the_search()
        => Assert.Contains(new ServiceCollection().AddEcrApplication(), s => s.ServiceType == typeof(MonthsByVersion));

    private AccessProfile Person(string closed)
    {
        var person = new AccessBuilder { UserId = UserId }.Permission("Document.View").Permission("Calculation.Recalculate")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Submit);
        return (closed switch
        {
            "none" => person,
            "REMOVED" => person.Deny(ResourceKind.Sheet, _removed.Id),
            _ => person.Deny(ResourceKind.Sheet, _former.Id),
        }).Build();
    }

    private static void ExpectMonth(bool named, IReadOnlyList<ValidationMessage>? messages)
    {
        var found = Assert.Single(messages!, m => SubmitBlockChecks.IsAboutOtherMonths(m.MessageKey));
        Assert.Equal(named, found.MessageKey != SubmitBlockChecks.StaleMonthsHiddenMessageKey);
        Assert.Equal(named ? "2026-01" : null, found.Params?.GetValueOrDefault("months"));
    }

    private ServiceProvider Services(AccessProfile reader)
    {
        var results = Substitute.For<IValidationResultStore>();
        results.GetLatestAsync(DocumentId, February, Arg.Any<CancellationToken>())
            .Returns(new ValidationSummary(DocumentId, February, Ran.AddDays(2), 0, 0, 0, "[]"));
        var documents = Substitute.For<IDocumentStore>();
        documents.FindTemplateIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(TemplateId);
        documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns([_renamed.Id]);
        documents.HasSheetAsync(DocumentId, _renamed.Id, Arg.Any<CancellationToken>()).Returns(true);
        documents.GetTemplateVersionIdForPeriodAsync(DocumentId, February, Arg.Any<CancellationToken>()).Returns(2);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(_today);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(reader);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.CanSubmitAsync(Arg.Any<AccessProfile>(), DocumentId, _renamed.Id, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, _all));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        user.Language.Returns("en");
        var router = Substitute.For<IMonthColumnRouter>();
        router.RoutesComputedVersion(2).Returns(true);
        router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, 2));
        var rows = Substitute.For<IRowStore>();
        rows.GetOrphanedRowIdsAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([]);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>());
        rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new TableInstanceRef(1, DocumentId, _renamed.Tables[0].Id, 2, February)]);
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStatesAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>().ToDictionary(m => m, _ => (PeriodState?)PeriodState.Open));
        periods.FindRecalculationWindowAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(RecalculationWindowState.Open);
        var versions = Substitute.For<ITemplateVersionStore>();
        versions.ListFormulaDependenciesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        var timeline = Substitute.For<IProjectVersionTimeline>();
        timeline.VersionOfAsync(AccessBuilder.ProjectId, TemplateId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<int>(2) == January ? 1 : 2);

        var cells = Substitute.For<ICellStore>();
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>());
        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ExpressionValue>());
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));

        var workflow = Substitute.For<IWorkflowStore>();
        workflow.GetSubmissionMomentsAsync(DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns(new Dictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>());

        return new ServiceCollection()
            .AddSingleton(results).AddSingleton(documents).AddSingleton(metadata).AddSingleton(access).AddSingleton(user).AddSingleton(router).AddSingleton(rows)
            .AddSingleton(periods).AddSingleton(versions).AddSingleton(timeline).AddSingleton(_paths).AddSingleton(Methodologies())
            .AddSingleton(Substitute.For<IUiStringCatalog>()).AddSingleton(cells).AddSingleton(headers).AddSingleton(work)
            .AddSingleton(new ValidationEngine(new RealFormulaEngine())).AddSingleton(workflow)
            .AddSingleton(Substitute.For<IRegistryStore>()).AddSingleton(Substitute.For<IClock>()).AddSingleton(Substitute.For<IAuditWriter>())
            .AddSingleton(Substitute.For<ISheetEditGate>()).AddSingleton(Substitute.For<ISubmitRecalculation>())
            .AddScoped<MonthsByVersion>()
            .BuildServiceProvider();
    }

    /// <summary>The input of January changed after its calculation; February is up to date.</summary>
    private static IMethodologyStore Methodologies()
    {
        static CalculationFreshness Of(int month)
        {
            DateTime? changed = month == January ? Ran.AddDays(1) : null;
            return new CalculationFreshness(Ran, changed) { RunStartedAt = Ran, LastInputAt = changed };
        }

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(DocumentId, Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Of(call.ArgAt<int>(1)));
        methodologies.GetCalculationFreshnessManyAsync(
                DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(1).ToDictionary(m => m, Of));
        methodologies.GetLastInputByTableAsync(
                DocumentId, Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<int>(1) == January
                ? call.ArgAt<IReadOnlyCollection<int>>(3).ToDictionary(t => t, _ => Ran.AddDays(1))
                : new Dictionary<int, DateTime>());
        methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([5]);
        return methodologies;
    }

    private static TableDef Table(TemplateBuilder builder, SheetDef sheet)
    {
        var table = builder.Table(sheet, "T");
        for (var month = 1; month <= 12; month++)
        {
            builder.Column(table, $"M{month:00}", isMonthColumn: true);
        }

        builder.Row(table, "F_Total");
        return table;
    }
}
