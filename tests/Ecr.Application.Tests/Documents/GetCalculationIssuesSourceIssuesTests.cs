// tests/Ecr.Application.Tests/Documents/GetCalculationIssuesSourceIssuesTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// B80 (N4, R3.2): поле <c>sourceIssues</c> відповіді <c>GET /documents/{id}/calculation-issues</c> — проблеми
/// документа-джерела з <see cref="ISourceIssueReader"/>; документ-джерело, якого читач не може відкрити, не називається.
/// </summary>
/// <remarks>
/// ⛔ D-6 / R4.5: читач без доступу до документа-джерела бачить вид проблеми й місяці, але НЕ id, код проєкту, ключ і
/// момент затвердження джерела. Мутацію видимості (Deny) запускає незалежний аудитор (AU), не автор — рядок мутації у
/// звіті N4.
/// </remarks>
public sealed class GetCalculationIssuesSourceIssuesTests
{
    private const long Document = 900;
    private const long Source = 77;
    private const int Period = 209903;
    private static readonly DateTime SourceApproved = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LandApproved = new(2026, 11, 18, 9, 0, 0, DateTimeKind.Utc);

    private static readonly SourceIssueRow Changed = new(
        ISourceIssueReader.SourceChangedAfterApproval, Period, 3, Period, Source, "HSE400_PRJ", "HSE400-2099",
        SourceApproved, LandApproved);

    /// <summary>Пара: сховище нічого не віддає (стан <c>Any</c>) — поле <c>null</c>; віддає — поле заповнене.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Без_проблем_джерела_поле_null_з_проблемою_заповнене(bool hasIssue)
    {
        var handler = Arrange(hasIssue ? [Changed] : [], sourceVisible: true, out _);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        if (!hasIssue)
        {
            Assert.Null(result.SourceIssues);
            return;
        }

        var issue = Assert.Single(result.SourceIssues!);
        Assert.Equal(ISourceIssueReader.SourceChangedAfterApproval, issue.Kind);
        Assert.Equal((3, Period), (issue.MonthNumber, issue.SourcePeriodKey));
    }

    /// <summary>Allow: читач може відкрити документ-джерело — id, код проєкту, ключ і момент затвердження названо.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Читач_джерела_бачить_документ_джерело()
    {
        var handler = Arrange([Changed], sourceVisible: true, out _);

        var issue = Assert.Single((await handler.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!);

        Assert.Equal(Source, issue.SourceDocumentId);
        Assert.Equal("HSE400_PRJ", issue.SourceProjectCode);
        Assert.Equal("HSE400-2099", issue.SourceDocumentKey);
        Assert.Equal(SourceApproved, issue.SourceApprovedAt);
        Assert.Equal(LandApproved, issue.ApprovedAt);
    }

    /// <summary>
    /// Deny: читач НЕ може відкрити документ-джерело — вид і місяці є, а id, код проєкту, ключ і момент затвердження
    /// джерела — <c>null</c>; жодне поле не несе коду чи назви проєкту джерела.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Читач_без_доступу_до_джерела_бачить_проблему_без_документа_джерела()
    {
        var handler = Arrange([Changed], sourceVisible: false, out _);

        var result = await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        var issue = Assert.Single(result.SourceIssues!);
        Assert.Equal(ISourceIssueReader.SourceChangedAfterApproval, issue.Kind);
        Assert.Equal((3, Period), (issue.MonthNumber, issue.SourcePeriodKey));
        Assert.Null(issue.SourceDocumentId);
        Assert.Null(issue.SourceProjectCode);
        Assert.Null(issue.SourceDocumentKey);
        Assert.Null(issue.SourceApprovedAt);
        Assert.Equal(LandApproved, issue.ApprovedAt);

        var text = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.DoesNotContain("HSE400_PRJ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HSE400-2099", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ F5-R (D-570): рядок Any несе момент зміни даних джерела (<c>sourceChangedAt</c>) — і читачеві без доступу до
    /// джерела (момент документа-джерела не називає); затвердження джерела — <c>null</c>.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Decision", "D-570")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Рядок_Any_несе_момент_зміни_джерела(bool sourceVisible)
    {
        var changedAt = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
        var handler = Arrange([Changed with { SourceApprovedAt = null, SourceChangedAt = changedAt }], sourceVisible, out _);

        var issue = Assert.Single((await handler.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!);

        Assert.Equal(ISourceIssueReader.SourceChangedAfterApproval, issue.Kind);
        Assert.Equal(changedAt, issue.SourceChangedAt);
        Assert.Null(issue.SourceApprovedAt);
        Assert.Equal(sourceVisible ? Source : null, issue.SourceDocumentId);
    }

    /// <summary>
    /// A row about approved sheets names those the reader sees; when all of them are hidden from him, there is no row. A row about the whole
    /// month stays as it is.
    /// </summary>
    /// <remarks>Could not be red before the repair: a row had no sheets.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "sweep-B-1")]
    public async Task Only_visible_approved_sheets_are_named()
    {
        var template = new TemplateBuilder();
        var (seen, hidden) = (template.Sheet("SEEN"), template.Sheet("HIDDEN"));
        template.Table(seen, "T1");
        template.Table(hidden, "T2");
        var profile = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Deny(ResourceKind.Sheet, hidden.Id)
            .Build();
        SourceIssueSheet Named(Ecr.Domain.Entities.Configuration.SheetDef sheet, string name)
            => new(sheet.Id, new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = name }));
        var handler = Arrange(
            [
                Changed with { ApprovedSheets = [Named(seen, "Seen"), Named(hidden, "Hidden")] },
                Changed with { MonthNumber = 4, ApprovedSheets = [Named(hidden, "Hidden")] },
                Changed with { MonthNumber = 5 },
            ],
            sourceVisible: true, out _, out var access);
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build()));

        var issues = (await handler.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!;

        Assert.Equal(
            ["3: Seen", "5: the month"],
            issues.Select(i => $"{i.MonthNumber}: {(i.ApprovedSheets is null ? "the month" : string.Join(", ", i.ApprovedSheets.Select(s => s.Values["en"])))}"));
    }

    /// <summary>
    /// The moment of a row about two approved sheets is the earliest of the two. A reader who sees only one of them is not given that moment
    /// as the approval of his sheet.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task The_moment_of_a_row_is_that_of_the_sheets_it_names(bool limited)
    {
        var template = new TemplateBuilder();
        var (later, earlier) = (template.Sheet("LATER"), template.Sheet("EARLIER"));
        template.Table(later, "T1");
        template.Table(earlier, "T2");
        var rights = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        var profile = (limited ? rights.Deny(ResourceKind.Sheet, earlier.Id) : rights).Build();
        SourceIssueSheet Named(Ecr.Domain.Entities.Configuration.SheetDef sheet, string name)
            => new(sheet.Id, new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = name }));
        var handler = Arrange(
            [Changed with { ApprovedSheets = [Named(later, "Later"), Named(earlier, "Earlier")] }], sourceVisible: true, out _, out var access);
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build()));

        var issue = Assert.Single((await handler.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!);

        Assert.Equal(limited ? "Later" : "Later, Earlier", string.Join(", ", issue.ApprovedSheets!.Select(s => s.Values["en"])));
        Assert.Equal(!limited, issue.ApprovedAt == LandApproved);
    }

    /// <summary>
    /// One month, one kind, two sources. A change after the approval: a row for each source the reader may open and one, without a name, for
    /// all the others. Any other kind stays one row, because the document list counts such months once; it names a source he may open.
    /// </summary>
    /// <remarks>Red before the repair: one row about the first source, without a name when he may open only the second one.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "sweep-B-1")]
    [InlineData(ISourceIssueReader.SourceChangedAfterApproval, "77,78,79", "77 78 79")]
    [InlineData(ISourceIssueReader.SourceChangedAfterApproval, "78", "78 -")]
    [InlineData(ISourceIssueReader.SourceChangedAfterApproval, "", "-")]
    [InlineData(ISourceIssueReader.SourceMonthNotApproved, "77,78,79", "77")]
    [InlineData(ISourceIssueReader.SourceMonthNotApproved, "78", "78")]
    [InlineData(ISourceIssueReader.SourceMonthNotApproved, "", "-")]
    public async Task Sources_of_one_month_are_named_as_far_as_the_reader_may_open_them(string kind, string open, string expected)
    {
        long[] sources = [Source, 78, 79];
        var month = SourceIssueRow.Join([.. sources.Select(id => Changed with { Kind = kind, SourceDocumentId = id })]);
        var handler = Arrange([month], sourceVisible: true, out _, out var access);
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
              .Returns(open.Split(',', StringSplitOptions.RemoveEmptyEntries)
                  .ToDictionary(id => long.Parse(id, System.Globalization.CultureInfo.InvariantCulture), _ => EditDecision.Allow()));

        var issues = (await handler.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!;

        Assert.Equal(expected, string.Join(' ', issues.Select(i => i.SourceDocumentId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-")));
        Assert.All(issues, i => Assert.Equal(kind, i.Kind));
        await access.Received(1).CanReadDocumentsAsync(
            Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>In a closed month nothing can be recalculated; a reader who does not see every sheet is told so too.</summary>
    /// <remarks>Red before the repair: joined again from the sources, the row said that the month can be recalculated.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "sweep-B-1")]
    public async Task Two_sources_of_a_closed_month_stay_about_a_closed_month()
    {
        var template = new TemplateBuilder();
        var (seen, hidden) = (template.Sheet("SEEN"), template.Sheet("HIDDEN"));
        template.Table(seen, "T1");
        template.Table(hidden, "T2");
        var profile = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Deny(ResourceKind.Sheet, hidden.Id)
            .Build();
        var outdated = Changed with { Kind = ISourceIssueReader.SourceChangedAfterCalculation, ApprovedAt = null };
        var month = SourceIssueRow.Join([outdated, outdated with { SourceDocumentId = 78 }]) with { Kind = ISourceIssueReader.SourceChangedInClosedMonth };
        var handler = Arrange([], sourceVisible: true, out var reader, out var access);
        reader.ListOutdatedMonthsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([month]);
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(DocumentReadScope.For(profile, AccessBuilder.ProjectId, template.Build()));

        var issue = Assert.Single((await handler.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!);

        Assert.Equal((ISourceIssueReader.SourceChangedInClosedMonth, (long?)Source), (issue.Kind, issue.SourceDocumentId));
    }

    /// <summary>Several source documents, one of them closed to the reader: each issue by its own document, one command for all.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "source-month-names")]
    public async Task Several_source_documents_are_asked_with_one_command()
    {
        var other = Changed with { SourceDocumentId = 78, SourceDocumentKey = "OTHER-2099", MonthNumber = 4 };
        var handler = Arrange([Changed, other, Changed with { MonthNumber = 5 }], sourceVisible: true, out _, out var access);

        var issues = (await handler.HandleAsync(Document, Period, null, CancellationToken.None)).SourceIssues!;

        Assert.Equal([(3, (long?)Source), (4, null), (5, Source)], issues.Select(i => (i.MonthNumber, i.SourceDocumentId)));
        Assert.Null(issues[1].SourceDocumentKey);
        await access.Received(1).CanReadDocumentsAsync(
            Arg.Any<AccessProfile>(), Arg.Is<IReadOnlyCollection<long>>(ids => ids.SequenceEqual(new long[] { Source, 78 })), Arg.Any<CancellationToken>());
        await access.DidNotReceive().CanReadDocumentAsync(Arg.Any<AccessProfile>(), Source, Arg.Any<CancellationToken>());
    }

    /// <summary>Сховищу передається запитаний період; без рядків проблем розрахунку поле все одно рахується.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Періоди_запиту_передаються_сховищу()
    {
        var handler = Arrange([Changed], sourceVisible: true, out var reader);

        await handler.HandleAsync(Document, Period, null, CancellationToken.None);

        await reader.Received(1).ListSourceIssuesAsync(
            Document, Arg.Is<IReadOnlyCollection<int>>(p => p.SequenceEqual(new[] { Period })), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ b30 (огляд R3 HIGH-1): заступник, звужений СІЧНЕМ, у річному документі (<c>year=true</c>) отримує проблеми джерела лише
    /// січня — сховищу лютий не передається, і в відповіді лютого немає; запит одного періоду лютого — 404, як картка.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЇ («build OK», червоно): у <c>GetCalculationIssuesHandler</c> рік без <c>VisiblePeriodsAsync</c> (усі місяці
    /// календаря) — лютий у відповіді; один період через <c>RequireVisibleAsync</c> без періоду — 200 замість 404.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task B30_заступник_на_місяць_не_отримує_проблем_джерела_інших_місяців()
    {
        const int january = 209901;
        const int february = 209902;
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(NarrowedToMonth(january));

        // Документ видимий «у будь-якому місяці області» (як до фіксу) — межу дає лише місяць.
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, january, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, february, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Deny(EditDenyReason.NoGrant));
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, EditDecision> { [Source] = EditDecision.Allow() });

        // Every table is open here: the months come from the visibility of the document, not from the tables.
        var template = new TemplateBuilder();
        template.Table(template.Sheet("S1"), "T1");
        var open = new AccessBuilder { UserId = 9 }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();
        var tables = DocumentReadScope.For(open, AccessBuilder.ProjectId, template.Build());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(tables);

        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Document, Arg.Any<int>(), null, Arg.Any<CancellationToken>()).Returns([]);
        var reader = Substitute.For<ISourceIssueReader>();
        reader.ListSourceIssuesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
              .Returns(call => (IReadOnlyList<SourceIssueRow>)[.. call.ArgAt<IReadOnlyCollection<int>>(1)
                  .Select(p => Changed with { PeriodKey = p, MonthNumber = p % 100, SourcePeriodKey = p })]);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.GetDocumentAsync(Document, Arg.Any<Ecr.Domain.ValueObjects.PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns(new MonthRoutingDocument(Document, AccessBuilder.ProjectId, 9));
        router.RoutesComputedVersion(9).Returns(true);
        router.YearPeriodKeysAsync(AccessBuilder.ProjectId, 2099, Arg.Any<CancellationToken>())
              .Returns((IReadOnlyList<int>)[january, february]);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var handler = new GetCalculationIssuesHandler(issues, access, user, monthRouter: router, sourceIssues: reader);

        var year = await handler.HandleAsync(Document, january, null, CancellationToken.None, year: true);

        var issue = Assert.Single(year.SourceIssues!);
        Assert.Equal((1, january), (issue.MonthNumber, issue.SourcePeriodKey));

        // The year was really asked for: without the calendar the answer is the one month of the address, and the limit is not looked at.
        await router.Received(1).YearPeriodKeysAsync(AccessBuilder.ProjectId, 2099, Arg.Any<CancellationToken>());
        await reader.DidNotReceive().ListSourceIssuesAsync(
            Document, Arg.Is<IReadOnlyCollection<int>>(p => p.Contains(february)), Arg.Any<CancellationToken>());
        await Assert.ThrowsAsync<Ecr.Application.Errors.NotFoundException>(
            () => handler.HandleAsync(Document, february, null, CancellationToken.None));
    }

    /// <summary>Заступник (режим власника) у проєкті, звужений одним місяцем.</summary>
    private static AccessProfile NarrowedToMonth(int periodKey)
    {
        var layer = new NarrowedAccess(
            null, new Ecr.Domain.ValueObjects.PeriodKey(periodKey), new Ecr.Domain.ValueObjects.PeriodKey(periodKey),
            new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int> { 5 }, new HashSet<string>())
        {
            ActsAsDeputy = true,
        };
        var baseProfile = new AccessBuilder { UserId = 9 }.Permission(GetCalculationIssuesHandler.Permission).Build();

        return new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int> { AccessBuilder.ProjectId },
            CacheKey = baseProfile.CacheKey,
            UserId = 9,
            SecurityStamp = baseProfile.SecurityStamp,
            Permissions = baseProfile.Permissions,
            Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int> { 5 },
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [AccessBuilder.ProjectId] = new(
                    new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed = [layer],
                },
            },
        };
    }

    private static GetCalculationIssuesHandler Arrange(
        IReadOnlyList<SourceIssueRow> rows, bool sourceVisible, out ISourceIssueReader reader)
        => Arrange(rows, sourceVisible, out reader, out _);

    private static GetCalculationIssuesHandler Arrange(
        IReadOnlyList<SourceIssueRow> rows, bool sourceVisible, out ISourceIssueReader reader, out IAccessDecisionService access)
    {
        var profile = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationIssuesHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build();

        access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, EditDecision> { [Source] = sourceVisible ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant) });

        // Рядків проблем розрахунку немає — поле джерела не залежить від них.
        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Document, Period, null, Arg.Any<CancellationToken>()).Returns([]);

        reader = Substitute.For<ISourceIssueReader>();
        reader.ListSourceIssuesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
              .Returns(rows);

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        return new GetCalculationIssuesHandler(issues, access, user, sourceIssues: reader);
    }
}
