// tests/Ecr.Application.Tests/Documents/RowStatusVisibilityTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.CalculationYear;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ R3 F2 (review MED-3): a reader denied the status column (or a result column of the table) must not learn «inactive /
/// empty status» or the methodology codes from the row inspector — the rule of methodology numbers.
/// </summary>
/// <remarks>
/// Mutations (build OK): drop the <c>CanSee</c> check in <c>GetRowCalculationStatusHandler</c> — «hidden» cases red; do not add
/// the exclusion rule columns in <c>RequiredColumnsAsync</c> — the status column case is red.
/// </remarks>
public sealed class RowStatusVisibilityTests
{
    private const long Document = 96;
    private const long Instance = 570;
    private const int Period = 202601;
    private const int Version = 2;

    [Theory]
    [InlineData("none", true)]
    [InlineData("other", true)]
    [InlineData("status", false)]
    [InlineData("result", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC8")]
    public async Task Схована_колонка_статусу_чи_результату_ховає_статус_рядка(string denied, bool visible)
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = template.Sheet("S03");
        var table = template.Table(sheet, "T3_00");
        var status = template.Column(table, "Land_Status", CellDataType.String);
        var result = template.Column(table, "Total", CellDataType.Decimal);
        var other = template.Column(table, "Note", CellDataType.String);
        var snapshot = template.Build();

        var profile = new AccessBuilder { UserId = 9 }
            .Permission(GetRowCalculationStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (denied != "none")
        {
            profile.Deny(ResourceKind.Column, denied == "status" ? status.Id : denied == "result" ? result.Id : other.Id);
        }

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile.Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(Instance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(Instance, Document, table.Id, Version, Period));
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs([new ColumnResultBinding(table.Id, result.Id, 7, "Total", "{}", [71])]);
        var exclusion = Substitute.For<IRowExclusion>();
        exclusion.ForVersionsAsync(Version, table.Id, Arg.Any<IReadOnlyCollection<RowExclusionVersion>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, RowExclusionRule> { [71] = new StatusRule(status.Id) });
        var statuses = Substitute.For<ICalculationRowStatusStore>();
        statuses.ReadCurrentAsync(Document, Period, Instance, "R1", Arg.Any<CancellationToken>())
            .Returns([new RowStatusRow(Instance, "R1", 7, "SECRET_METHOD", RowCalculationReason.ExcludedInactive, 5)]);

        var dto = await new GetRowCalculationStatusHandler(
                statuses, rows, new RowStatusVisibility(methodologies, exclusion), access, user)
            .HandleAsync(Document, Period, Instance, "R1", CancellationToken.None);

        Assert.Equal(visible ? "NotCalculatedInactive" : null, dto.Status);
        Assert.Equal(visible ? ["SECRET_METHOD"] : [], dto.NotCountedBy.Select(m => m.Code));
        Assert.Empty(dto.CountedBy);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Таблиця_без_прив_язок_для_вузького_читача_закрита()
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var table = template.Table(template.Sheet("S03"), "T3_00");
        template.Column(table, "Land_Status", CellDataType.String);
        var scope = DocumentReadScope.For(
            new AccessBuilder { UserId = 9 }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
            AccessBuilder.ProjectId, template.Build());
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).ReturnsForAnyArgs([]);

        var required = await new RowStatusVisibility(methodologies, Substitute.For<IRowExclusion>())
            .RequiredColumnsAsync(1, [202601], [(Version, table.Id)], CancellationToken.None);

        Assert.True(scope.CanReadTable(table.Id));
        Assert.False(RowStatusVisibility.CanSee(required, scope, scope, table.Id));
    }

    /// <summary>
    /// Fail closed (export of the year): a status line of a table with no entry in the required columns (no bindings) is dropped
    /// for a narrowed reader, one with a readable entry is kept. Mutation: keep the lines of tables absent from the map — red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC9")]
    public void Фільтр_експорту_закриває_таблицю_без_запису_і_лишає_читабельну()
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var open = template.Table(template.Sheet("S03"), "T3_00");
        var status = template.Column(open, "Land_Status", CellDataType.String);
        var closed = template.Table(template.Sheet("S04"), "T4_00");
        var scope = DocumentReadScope.For(
            new AccessBuilder { UserId = 9 }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
            AccessBuilder.ProjectId, template.Build());
        var required = new Dictionary<int, RowStatusColumns> { [open.Id] = new(new HashSet<int>(), new HashSet<int> { status.Id }) };
        RowStatusYearLine Line(int table) => new(202601, table, null, "S", "T", "R1", "M", RowCalculationReason.Counted);

        var kept = RowStatusVisibility.Filter([Line(open.Id), Line(closed.Id)], required, _ => scope, _ => scope);

        Assert.Equal([open.Id], kept.Select(l => l.TableDefId));
    }

    /// <summary>The year workbook asks two limits per month: of the month for the table, of the owner month for the status column.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "Q-17")]
    public void A_line_of_the_year_needs_both_limits_of_its_month()
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var table = template.Table(template.Sheet("S03"), "T3_00");
        var status = template.Column(table, "Land_Status", CellDataType.String);
        var snapshot = template.Build();
        var open = DocumentReadScope.For(
            new AccessBuilder { UserId = 9 }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
            AccessBuilder.ProjectId, snapshot);
        var closed = DocumentReadScope.For(new AccessBuilder { UserId = 9 }.Build(), AccessBuilder.ProjectId, snapshot);
        var required = new Dictionary<int, RowStatusColumns> { [table.Id] = new(new HashSet<int>(), new HashSet<int> { status.Id }) };
        RowStatusYearLine[] lines = [.. Enumerable.Range(202601, 3)
            .Select(p => new RowStatusYearLine(p, table.Id, null, "S", "T", "R1", "M", RowCalculationReason.Counted))];

        var kept = RowStatusVisibility.Filter(
            lines, required, period => period == 202602 ? closed : open, period => period == 202603 ? closed : open);

        Assert.Equal([202601], kept.Select(l => l.PeriodKey));
    }

    /// <summary>
    /// Q-17: the status of a row is the content of the status column, so the month that column belongs to decides; the result
    /// columns are asked in the opened month, so a reader of one month keeps the statuses of the rows whose status column he sees.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "Q-17")]
    [InlineData("status", 202601, true)]
    [InlineData("status", 202609, false)]
    [InlineData("result", 202609, true)]
    [InlineData("none", 202609, true)]
    public async Task The_status_of_a_row_follows_the_month_of_its_status_column(string ofJanuary, int readsFrom, bool visible)
    {
        var (status, inWorkbook) = await StatusOfSeptemberAsync(ofJanuary, readsFrom, (table, result, _) =>
        {
            var methodologies = Substitute.For<IMethodologyStore>();
            methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                .ReturnsForAnyArgs([new ColumnResultBinding(table, result, 7, "Total", "{}", [71])]);
            return methodologies;
        });

        // The year workbook of the same reader names the same rows.
        Assert.Equal(visible ? "NotCalculatedInactive" : null, status);
        Assert.Equal(visible ? ["R1"] : [], inWorkbook);
    }

    /// <summary>
    /// Both rules together: the approval says WHICH columns the status of the month was made of (R4), the month a column belongs to
    /// says who may see it (Q-17). September was approved with a methodology that reads the status column of January; since then
    /// another one is bound that reads no status column.
    /// </summary>
    /// <remarks>
    /// Mutations: the present bindings in <c>RequiredColumnsAsync</c> - the first case shows the status to a reader of September alone;
    /// the read limits of the opened month for the status columns - the same.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "Q-17")]
    [InlineData(true, 202609, false)]
    [InlineData(true, 202601, true)]
    [InlineData(false, 202609, true)]
    public async Task An_approved_month_asks_a_reader_for_the_columns_of_its_approval_in_their_own_month(bool approved, int readsFrom, bool visible)
    {
        var (status, inWorkbook) = await StatusOfSeptemberAsync("status", readsFrom, (table, result, other) =>
        {
            var methodologies = Substitute.For<IMethodologyStore, IApprovedResultBindings>();
            ((IApprovedResultBindings)methodologies)
                .GetResultBindingsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>>(), true, Arg.Any<CancellationToken>())
                .Returns(call => new ResultBindings(
                    [new ColumnResultBinding(table, other, 8, "Later", "{}", [81])],
                    approved && call.ArgAt<IReadOnlyCollection<int>>(1).Contains(202609)
                        ? [new ApprovedTableBindings(202609, null, table, [new ColumnResultBinding(table, result, 7, "Total", "{}", [71])])]
                        : []));
            return methodologies;
        });

        Assert.Equal(visible ? "NotCalculatedInactive" : null, status);
        Assert.Equal(visible ? ["R1"] : [], inWorkbook);
    }

    /// <summary>What reader 9 learns about row R1 in September: the status in the row inspector and the rows of the year workbook.</summary>
    private static async Task<(string? Status, IReadOnlyList<string?> InWorkbook)> StatusOfSeptemberAsync(
        string ofJanuary, int readsFrom, Func<int, int, int, IMethodologyStore> store)
    {
        const int September = 202609;
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var table = template.Table(template.Sheet("S03"), "T3_00");
        var status = template.Column(table, "Land_Status", CellDataType.String);
        var result = template.Column(table, "Total", CellDataType.Decimal);
        var other = template.Column(table, "Later", CellDataType.Decimal);
        var snapshot = template.Build();

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(NarrowedReader.Of(readsFrom, September, GetRowCalculationStatusHandler.Permission));
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(Instance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(Instance, Document, table.Id, Version, September));
        var methodologies = store(table.Id, result.Id, other.Id);
        var exclusion = Substitute.For<IRowExclusion>();
        exclusion.ForVersionsAsync(Version, table.Id, Arg.Any<IReadOnlyCollection<RowExclusionVersion>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<RowExclusionVersion>>().Any(v => v.MethodologyVersionId == 71)
                ? new Dictionary<int, RowExclusionRule> { [71] = new StatusRule(status.Id) }
                : new Dictionary<int, RowExclusionRule>());
        var statuses = Substitute.For<ICalculationRowStatusStore>();
        statuses.ReadCurrentAsync(Document, September, Instance, "R1", Arg.Any<CancellationToken>())
            .Returns([new RowStatusRow(Instance, "R1", 7, "METHOD", RowCalculationReason.ExcludedInactive, 5)]);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
        router.GetDocumentAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, Version));
        ForeignColumn[] foreign = ofJanuary == "none" ? [] : [new(ofJanuary == "status" ? status : result, new PeriodKey(202601))];
        router.ForeignColumnsAsync(
                Arg.Any<MonthRoutingDocument>(), Arg.Any<TableDef>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(foreign);

        using var services = new ServiceCollection()
            .AddSingleton(methodologies).AddSingleton(exclusion).AddSingleton(router).AddSingleton(metadata)
            .AddSingleton<RowStatusVisibility>().BuildServiceProvider();
        var dto = await new GetRowCalculationStatusHandler(
                statuses, rows, services.GetRequiredService<RowStatusVisibility>(), access, user)
            .HandleAsync(Document, September, Instance, "R1", CancellationToken.None);

        statuses.ReadYearAsync(Document, September / 100, Arg.Any<CancellationToken>())
            .Returns([new RowStatusYearLine(
                September, table.Id, null, "S03", "T3_00", "R1", "METHOD", RowCalculationReason.ExcludedInactive, Version)]);
        var sheet = await StatusSheetOfTheYearAsync(
            access, metadata, methodologies, statuses, services.GetRequiredService<RowStatusVisibility>(), September / 100);
        return (dto.Status, [.. sheet.Rows.Select(r => r[4])]);
    }

    /// <summary>The sheet of row statuses that the export job writes for reader 9; the overview itself is empty.</summary>
    private static async Task<RegistryWorkbook> StatusSheetOfTheYearAsync(
        IAccessDecisionService access, IMetadataCache metadata, IMethodologyStore methodologies, ICalculationRowStatusStore statuses,
        RowStatusVisibility visibility, int year)
    {
        access.DocumentProjectIdAsync(Document, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);
        var reader = Substitute.For<ICalculationYearReader>();
        reader.ReadTableInstancesAsync(Document, Arg.Any<IReadOnlyList<int>>(), Arg.Any<CancellationToken>()).ReturnsForAnyArgs([]);
        reader.ReadYearAsync(Arg.Any<CalculationYearReadRequest>(), Arg.Any<CancellationToken>()).Returns(CalculationYearFacts.Empty);
        var periods = Substitute.For<IPeriodStore>();
        periods.GetPeriodStatesAsync(default, default, default).ReturnsForAnyArgs([]);
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        IReadOnlyList<RegistryWorkbook> sheets = [];
        var writer = Substitute.For<IRegistryWorkbookWriter>();
        writer.WriteAsync(Arg.Do<IReadOnlyList<RegistryWorkbook>>(s => sheets = s), Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream());

        var job = new ExcelExportJob(
            Substitute.For<IExcelExporter>(),
            new DocumentDataExporter(Substitute.For<ICellStore>(), Substitute.For<IRowStore>(), metadata, Substitute.For<IRegistryStore>()),
            Substitute.For<IExportStore>(), access,
            new CalculationYearViewBuilder(reader, metadata, methodologies, periods, units, access),
            writer, statuses, visibility);
        await job.ExecuteAsync(
            new ExcelExportTask(Document, new ExcelExportOptions(false, false, "en", 0), "year", RequestedByUserId: 9)
            {
                CalcResults = new CalculationYearExportSpec(year, "wide", null),
            },
            Substitute.For<IJobProgress>(),
            CancellationToken.None);

        return Assert.Single(sheets, s => s.SheetName == "Calculation status");
    }

    private sealed class StatusRule(int columnDefId) : RowExclusionRule
    {
        public override bool HasActivity => true;

        public override IReadOnlyList<int> ColumnIds => [columnDefId];

        public override RowExclusionOutcome Classify(Func<int, string?> valueOf) => RowExclusionOutcome.ExcludedInactive;
    }
}
