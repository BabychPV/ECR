using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// Показники методологій, прив'язані до колонки схованого від читача аркуша/таблиці, не віддаються
/// (<c>GET /documents/{id}/calculation-results</c>): число належить колонці, а колонку читач не бачить.
/// </summary>
/// <remarks>
/// Мутація (локально): прибрати блок <c>HasRestrictions</c> у <c>GetCalculationResultsHandler</c> —
/// червоніє перший тест; тест «без обмежень» тримає паритет звичайної ролі.
/// </remarks>
public sealed class CalculationResultsHiddenColumnTests
{
    private const long Document = 900;
    private const int Period = 202601;
    private const int Version = 10;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.14")]
    public async Task Показники_схованого_аркуша_не_віддаються_а_видимого_віддаються()
    {
        var (handler, hiddenSheetId) = Arrange(deny: true);
        Assert.True(hiddenSheetId > 0);

        var codes = (await handler.HandleAsync(Document, Period, CancellationToken.None)).Select(d => d.OutputCode).ToList();

        Assert.Equal(["OUT_A"], codes);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-6.14")]
    public async Task Без_обмежень_віддаються_усі_показники()
    {
        var (handler, _) = Arrange(deny: false);

        var codes = (await handler.HandleAsync(Document, Period, CancellationToken.None)).Select(d => d.OutputCode).Order().ToList();

        Assert.Equal(["OUT_A", "OUT_B"], codes);
    }

    /// <remarks>
    /// D-401: однойменний вихід у двох таблицях — читач бачить число лише видимої таблиці (за екземпляром).
    /// Мутація: прибрати фільтр за <c>TableDefId</c> екземпляра — обидва рядки зникають.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Однойменний_вихід_двох_таблиць_видимий_читачеві_лише_для_видимої_таблиці()
    {
        var (handler, _) = Arrange(deny: true, sameOutputTwoTables: true);

        var rows = await handler.HandleAsync(Document, Period, CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal(11, row.TableInstanceId);
        Assert.Equal(1m, row.Value);
    }

    /// <summary>
    /// R4: a reader with narrowed rights sees a number by the column it is bound to. In an approved month that is the binding of the
    /// approval: the number does not disappear when it is switched off later, and does not appear through a binding made later.
    /// </summary>
    /// <remarks>Mutation: ask for the present bindings - red in both lines.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(true, "OUT_A")]
    [InlineData(false, "OUT_B")]
    public async Task A_narrowed_reader_sees_an_approved_month_by_the_bindings_of_the_approval(bool approved, string shown)
    {
        // At the approval OUT_A was bound to the visible table and OUT_B to the hidden one; now OUT_B is bound to the visible one only.
        var (handler, _) = Arrange(deny: true, reboundAfterApproval: true, approved: approved);

        var codes = (await handler.HandleAsync(Document, Period, CancellationToken.None)).Select(d => d.OutputCode);

        Assert.Equal([shown], codes);
    }

    private static (GetCalculationResultsHandler Handler, int HiddenSheetId) Arrange(
        bool deny, bool sameOutputTwoTables = false, bool reboundAfterApproval = false, bool approved = false)
    {
        var template = new TemplateBuilder();
        var visibleSheet = template.Sheet("S1");
        var visibleTable = template.Table(visibleSheet, "T1");
        var visibleColumn = template.Column(visibleTable, "C1");
        var hiddenSheet = template.Sheet("S2");
        var hiddenTable = template.Table(hiddenSheet, "T2");
        var hiddenColumn = template.Column(hiddenTable, "C2");
        var snapshot = template.Build();

        var builder = new AccessBuilder { UserId = 9 }
            .Permission(GetCalculationResultsHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (deny)
        {
            builder.Deny(ResourceKind.Sheet, hiddenSheet.Id);
        }

        var profile = builder.Build();

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));

        var rowStore = Substitute.For<IRowStore>();
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Document, Period, Arg.Any<CancellationToken>())
               .Returns(sameOutputTwoTables
                   ? [
                       new CalculationResultRow(Version, "R1", "OUT_X", 1m, 1, null, 11),
                       new CalculationResultRow(Version, "R1", "OUT_X", 2m, 1, null, 12),
                   ]
                   : [
                       new CalculationResultRow(Version, "R1", "OUT_A", 1m, 1, null),
                       new CalculationResultRow(Version, "R1", "OUT_B", 2m, 1, null),
                   ]);
        rowStore.GetTableInstancesAsync(Document, new Ecr.Domain.ValueObjects.PeriodKey(Period), Arg.Any<CancellationToken>())
                .Returns([
                    new TableInstanceRef(11, Document, visibleTable.Id, 1, Period),
                    new TableInstanceRef(12, Document, hiddenTable.Id, 1, Period),
                ]);

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                     .Returns(sameOutputTwoTables
                         ? [
                             new ColumnResultBinding(visibleTable.Id, visibleColumn.Id, 1, "OUT_X", "{}", [Version]),
                             new ColumnResultBinding(hiddenTable.Id, hiddenColumn.Id, 1, "OUT_X", "{}", [Version]),
                         ]
                         : [
                             new ColumnResultBinding(visibleTable.Id, visibleColumn.Id, 1, "OUT_A", "{}", [Version]),
                             new ColumnResultBinding(hiddenTable.Id, hiddenColumn.Id, 1, "OUT_B", "{}", [Version]),
                         ]);
        if (reboundAfterApproval)
        {
            methodologies = Substitute.For<IMethodologyStore, IApprovedResultBindings>();
            ((IApprovedResultBindings)methodologies)
                .GetResultBindingsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>>(), true, Arg.Any<CancellationToken>())
                .Returns(call => new ResultBindings(
                    [new ColumnResultBinding(visibleTable.Id, visibleColumn.Id, 1, "OUT_B", "{}", [Version])],
                    approved && call.ArgAt<IReadOnlyCollection<int>>(1).Contains(Period)
                        ? [
                            new ApprovedTableBindings(
                                Period, null, visibleTable.Id, [new ColumnResultBinding(visibleTable.Id, visibleColumn.Id, 1, "OUT_A", "{}", [Version])]),
                            new ApprovedTableBindings(
                                Period, null, hiddenTable.Id, [new ColumnResultBinding(hiddenTable.Id, hiddenColumn.Id, 1, "OUT_B", "{}", [Version])]),
                        ]
                        : []));
        }

        methodologies.GetVersionLabelsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                     .Returns(new Dictionary<int, MethodologyVersionLabel>());
        methodologies.GetCalculationFreshnessAsync(
                Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        return (new GetCalculationResultsHandler(results, methodologies, access, user, rowStore), hiddenSheet.Id);
    }
}
