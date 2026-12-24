// tests/Ecr.Application.Tests/Calculations/ResultBindingsTests.cs
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>R4: which bindings apply to a table in a month.</summary>
/// <remarks>Mutations: ignore the copy, take the present bindings for an empty approved list - red.</remarks>
public sealed class ResultBindingsTests
{
    private const int January = 202601;
    private const int February = 202602;

    private static ColumnResultBinding Binding(int table, string output) => new(table, 10, 1, output, "{}", [5]);

    private static readonly ResultBindings Read = new(
        [Binding(1, "NOW"), Binding(2, "OTHER")],
        [
            new ApprovedTableBindings(January, null, 1, [Binding(1, "THEN")]),
            new ApprovedTableBindings(January, 77, 1, []),
        ]);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(January, null, 1, "THEN")]
    [InlineData(February, null, 1, "NOW")]
    [InlineData(January, null, 2, "OTHER")]
    [InlineData(January, 77L, 1, "")]
    [InlineData(January, 78L, 1, "NOW")]
    public void An_approved_month_keeps_its_own_and_every_other_takes_the_present_ones(int period, long? copy, int table, string outputs)
        => Assert.Equal(outputs, string.Join(',', Read.Of(period, copy, table).Select(b => b.OutputCode)));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void A_whole_month_takes_each_table_by_its_own_approval()
    {
        Assert.Equal(["OTHER", "THEN"], Read.OfMonth(January).Select(b => b.OutputCode).Order());
        Assert.Equal(["NOW", "OTHER"], Read.OfMonth(February).Select(b => b.OutputCode).Order());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void The_copy_of_the_archive_applies_only_where_no_approval_holds_its_own()
    {
        var archived = Read.WithPresent([Binding(1, "ARCHIVE")]);

        Assert.Equal("THEN", Assert.Single(archived.Of(January, null, 1)).OutputCode);
        Assert.Equal("ARCHIVE", Assert.Single(archived.Of(February, null, 1)).OutputCode);
        Assert.Empty(archived.Of(February, null, 2));
    }
}
