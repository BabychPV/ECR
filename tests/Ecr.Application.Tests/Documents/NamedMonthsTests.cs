using Ecr.Application.Documents;
using Ecr.Application.Security;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using NamedMonths = Ecr.Application.Documents.NamedMonths;

namespace Ecr.Application.Tests.Documents;

/// <summary>The one rule for months, and sheets with months, in a refusal: by the limits of the document they belong to.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "fx-named-months-by-right")]
public sealed class NamedMonthsTests
{
    private const long Own = 41;
    private const long Source = 42;

    [Theory]
    [InlineData(Own, new[] { 202601, 202602 }, "2026-01, 2026-02")]
    [InlineData(Own, new[] { 202602, 202603 }, null)]
    [InlineData(Source, new[] { 202601, 202602 }, null)]
    [InlineData(Source, new[] { 202601 }, "2026-01")]
    [InlineData(Own, new[] { 202600 }, null)]
    public async Task Months_are_named_when_the_reader_sees_each_of_them_in_that_document(long documentId, int[] months, string? text)
    {
        var access = Access();
        var sees = NamedMonths.For(access, NarrowedReader.Of(202601, 202602), documents: null);

        Assert.Equal(text, await NamedMonths.TextAsync(documentId, months, sees, CancellationToken.None));
        Assert.Null(await NamedMonths.TextAsync(documentId, months, null, CancellationToken.None));
        await access.ReceivedWithAnyArgs(1).ReadScopeAsync(default!, default, default);
    }

    [Fact]
    public async Task A_reader_without_limits_sees_every_month_and_sheet_without_a_read()
    {
        var access = Access();
        var profile = new AccessBuilder { UserId = 9 }.Permission("Document.View").Build();

        Assert.Equal("2026-05", await NamedMonths.TextAsync(Own, [202605], NamedMonths.For(access, profile, documents: null), CancellationToken.None));
        var (seen, anyHidden) = await NamedMonths.SeenSheetsAsync(access, profile, Own, [("S", 202605)], CancellationToken.None);

        Assert.Equal(new[] { ("S", 202605) }, seen.ToArray());
        Assert.False(anyHidden);
        await access.DidNotReceiveWithAnyArgs().ReadScopeAsync(default!, default, default);
    }

    [Fact]
    public async Task Of_sheets_with_months_the_hidden_ones_are_left_out_and_reported()
    {
        (string, int)[] items = [("S", 202603), ("S", 202602), ("X", 202601), ("S", 202601)];

        var (seen, anyHidden) = await NamedMonths.SeenSheetsAsync(
            Access(), NarrowedReader.Of(202601, 202602), Own, items, CancellationToken.None);
        var (all, noneHidden) = await NamedMonths.SeenSheetsAsync(
            Access(), NarrowedReader.Of(202601, 202602), Own, [("S", 202602)], CancellationToken.None);

        Assert.Equal(new[] { ("S", 202602), ("S", 202601) }, seen.ToArray());
        Assert.True(anyHidden);
        Assert.Equal(new[] { ("S", 202602) }, all.ToArray());
        Assert.False(noneHidden);
    }

    /// <summary>The mark stands for months that are left out; with nothing left out an empty text stays empty.</summary>
    [Theory]
    [InlineData("", false, "")]
    [InlineData("", true, "…")]
    [InlineData("01.2026", false, "01.2026")]
    [InlineData("01.2026", true, "01.2026, …")]
    public void The_mark_stands_only_for_months_left_out(string named, bool anyHidden, string shown)
        => Assert.Equal(shown, NamedMonths.WithHidden(named, anyHidden));

    /// <summary>The own document is open from January to February, its source in January only.</summary>
    private static IAccessDecisionService Access()
    {
        var template = new TemplateBuilder();
        template.Column(template.Table(template.Sheet("S"), "T"), "C");
        var snapshot = template.Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(
                NarrowedReader.Of(202601, call.ArgAt<long>(1) == Source ? 202601 : 202602), AccessBuilder.ProjectId, snapshot));
        return access;
    }
}
