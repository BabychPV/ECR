using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// ✎ perf-doc93: пакет цілей подання (<see cref="GetSubmissionTargetHandler.HandleManyAsync"/>) рахує межі читання
/// документа РАЗ на пакет, а не на аркуш (Land, 20 аркушів: ~0,8 с на 20 однакових обчислень меж), і компактна форма
/// (<see cref="CompactSubmissionTargetDto"/>) відновлює повну без втрат.
/// Мутації: перевіряти видимість аркуша окремим <c>RequireSheetVisibleAsync</c> у пакеті → червоне (кількість читань меж);
/// прибрати відмову схованого аркуша в пакеті → червоне (схований аркуш отримав ціль).
/// </summary>
public sealed class SubmissionTargetsBatchTests
{
    private const long DocumentId = 96;
    private const int Period = 202_601;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Межі_читання_раз_на_пакет_а_схований_аркуш_без_цілі()
    {
        var f = Build(sheetCount: 6, hiddenSheet: 3);

        var items = await f.Handler.HandleManyAsync(
            DocumentId, Period, [.. Enumerable.Range(1, 6).Select(id => new SubmissionSheetRef(id, null))], CancellationToken.None);

        Assert.Equal(6, items.Count);
        Assert.Null(Assert.Single(items, i => i.SheetDefId == 3).Target);
        Assert.All(items.Where(i => i.SheetDefId != 3), i => Assert.NotNull(i.Target));

        // Раз на межі видимості аркушів + раз на межі таблиць — незалежно від числа аркушів (до: ≥ 2 на аркуш).
        var reads = f.Access.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IAccessDecisionService.ReadScopeAsync));
        Assert.InRange(reads, 1, 3);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Одиночний_запит_схованого_аркуша_відмовляє_як_і_раніше()
    {
        var f = Build(sheetCount: 6, hiddenSheet: 3);

        await Assert.ThrowsAnyAsync<Exception>(
            () => f.Handler.HandleAsync(DocumentId, 3, Period, CancellationToken.None));
        Assert.NotNull(await f.Handler.HandleAsync(DocumentId, 2, Period, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Компактна_форма_відновлює_повну_без_втрат()
    {
        var codes = new List<MonthColumnRefDto>
        {
            new(10, "M01", 1), new(10, "M02", 2), new(11, "X01", 1), new(10, "M03", 3),
        };
        var full = new SubmissionTargetDto(
            202_602, 202_603, [],
            [
                new MonthColumnStatusDto(10, "M01", 1, 202_601, DocumentStatus.Approved, CanReturn: true),
                new MonthColumnStatusDto(10, "M02", 2, 202_602, DocumentStatus.Submitted, CanDecide: true, UnapprovedSourcePeriodKey: 202_601),
            ],
            null, codes);

        var compact = CompactSubmissionTargetDto.TryFrom(full);

        Assert.NotNull(compact);
        Assert.Equal(2, compact.MonthStates.Count);
        Assert.Equal([10], compact.MonthTables);
        var back = compact.Expand();
        Assert.Equal(full.MonthColumns, back.MonthColumns);
        Assert.Equal(full.TargetPeriodKey, back.TargetPeriodKey);
        Assert.Equal(full.MonthColumnCodes, back.MonthColumnCodes);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Різний_стан_колонок_одного_місяця_дає_повну_форму()
    {
        var full = new SubmissionTargetDto(
            null, null, [],
            [
                new MonthColumnStatusDto(10, "M01", 1, 202_601, DocumentStatus.Approved),
                new MonthColumnStatusDto(11, "X01", 1, 202_601, DocumentStatus.Draft),
            ],
            null, [new(10, "M01", 1), new(11, "X01", 1)]);

        Assert.Null(CompactSubmissionTargetDto.TryFrom(full));
        var item = CompactSubmissionTargetItemDto.From(new SubmissionTargetItemDto(5, null, full));
        Assert.Null(item.Target);
        Assert.Same(full, item.Full);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Колонка_стану_поза_кодами_дає_повну_форму()
    {
        var full = new SubmissionTargetDto(
            null, null, [], [new MonthColumnStatusDto(10, "M01", 1, 202_601, DocumentStatus.Approved)], null, []);

        Assert.Null(CompactSubmissionTargetDto.TryFrom(full));
    }

    /// <summary>
    /// ✎ огляд #1079: той самий місяць двох років (грудень 2025 і 2026) — компактна форма зводить стан до коду колонки за
    /// номером місяця й не розрізнила б їх; раніше `ToDictionary` падав винятком на весь пакет. Тепер — повна форма.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Той_самий_місяць_двох_років_дає_повну_форму_без_винятку()
    {
        var full = new SubmissionTargetDto(
            null, null, [],
            [
                new MonthColumnStatusDto(10, "M12", 12, 202_512, DocumentStatus.Approved),
                new MonthColumnStatusDto(11, "Y12", 12, 202_612, DocumentStatus.Draft),
            ],
            null, [new(10, "M12", 12), new(11, "Y12", 12)]);

        Assert.Null(CompactSubmissionTargetDto.TryFrom(full));
        var item = CompactSubmissionTargetItemDto.From(new SubmissionTargetItemDto(5, null, full));
        Assert.Null(item.Target);
        Assert.Same(full, item.Full);
    }

    private static Fixture Build(int sheetCount, int hiddenSheet)
    {
        var workflow = Substitute.For<IWorkflowStore>();
        var documents = Substitute.For<IDocumentStore>();
        var metadata = Substitute.For<IMetadataCache>();
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        var clock = Substitute.For<IClock>();

        var sheets = new List<SheetDef>();
        for (var id = 1; id <= sheetCount; id++)
        {
            var sheet = new SheetDef(2, EcrCode.Create($"S{id}"), Text($"S{id}"), id);
            typeof(Entity<int>).GetProperty("Id")!.SetValue(sheet, id);
            sheets.Add(sheet);
        }

        var snapshot = new TemplateVersionSnapshot(
            2, 0, sheets, new Dictionary<int, ColumnDef>(), new Dictionary<(int, string), RowDef>());
        var profile = new AccessProfile
        {
            // Режим власника в проєкті документа: межі читання документа рахуються (HasRestrictions).
            OwnerScopedProjectIds = new HashSet<int> { 1 },
            CacheKey = "p",
            UserId = 9,
            SecurityStamp = "s",
            Permissions = new HashSet<string>(StringComparer.Ordinal) { "Document.View" },
            Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
            Denies = new HashSet<string>(StringComparer.Ordinal),
            RoleIds = new HashSet<int>(),
        };

        user.UserId.Returns(9);
        clock.UtcNow.Returns(new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc));
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(profile, DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(1);
        access.ReadScopeAsync(profile, DocumentId, Arg.Any<CancellationToken>())
            .Returns(_ => DocumentReadScope.For(
                new AccessBuilder()
                    .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
                    .Deny(ResourceKind.Sheet, hiddenSheet)
                    .Build(),
                AccessBuilder.ProjectId,
                snapshot));
        documents.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>())
            .Returns([.. Enumerable.Range(1, sheetCount)]);
        documents.HasSheetAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        documents.GetTemplateVersionIdForPeriodAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(2);
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(snapshot);
        workflow.GetSubmissionCalendarAsync(DocumentId, Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns(new SubmissionCalendar(
                ProjectStatus.Active, false, PeriodKind.Monthly,
                [new SubmissionCalendarPeriod(Period, PeriodState.Open, DocumentStatus.Draft)]));

        return new Fixture(new GetSubmissionTargetHandler(workflow, documents, metadata, access, user, clock), access);
    }

    private sealed record Fixture(GetSubmissionTargetHandler Handler, IAccessDecisionService Access);

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });
}
