// tests/Ecr.Application.Tests/Calculations/Scripting/ScriptTableColumnsTests.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.Scripting;

/// <summary>F338.1: which columns a script takes from a table it reads by name. What is not sure is the whole table.</summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Finding", "F338")]
public sealed class ScriptTableColumnsTests
{
    private const string Head = "rows from T1;\ntable G = T2;\ntable H = T3;\n";

    [Theory]
    [InlineData("Sum(G.V)", "V")]
    [InlineData("Sum(G.V where G.K == row.K)", "K,V")]
    [InlineData("Sum(G.V[period.Month] where G.K == row.K)", "K,V")]
    [InlineData("Sum(G.V * 2 + G.W where G.K in (\"a\", \"b\"))", "K,V,W")]
    [InlineData("Max(G.V / 1000)", "V")]
    [InlineData("First(G.V where G.K > row.K && G.Z != 0)", "K,V,Z")]
    [InlineData("Sum(G.V) + Sum(G.W)", "V,W")]
    public void The_columns_a_script_names_are_known(string expression, string columns)
        => Assert.Equal(columns, ColumnsOf(expression));

    /// <summary>
    /// A new row changes the number whatever is typed into it, or an empty cell of it makes a value or an error: any column may matter.
    /// The library is not known here, but what goes into it is. Mutations: <c>SkipsEmptyRow</c> that answers "yes" - all of them name their columns, red; the
    /// key or the argument of a missing library left out of the tree - the last two are red.
    /// </summary>
    [Theory]
    [InlineData("Count(G)")]
    [InlineData("Sum(G.V) + Count(G)")]
    [InlineData("Sum(G.V / G.W)")]
    [InlineData("Sum(G.V where G.V / G.W > 1)")]
    [InlineData("Sum(G.K == \"a\" ? 1 : 2)")]
    [InlineData("Sum(G.V * LIB.Rates[G.K])")]
    [InlineData("Sum(G.V * LIB.f(G.K))")]
    public void A_table_whose_new_rows_count_is_read_whole(string expression)
        => Assert.Equal("any", ColumnsOf(expression));

    /// <summary>A name the row does not hold itself is made of other columns of it. Mutation: without that line - red.</summary>
    [Fact]
    public void A_derived_name_is_any_column()
        => Assert.Equal("any", ColumnsOf("Sum(G.Duration)"));

    [Fact]
    public void Another_table_does_not_make_the_first_one_unknown()
    {
        var tables = ScriptTableColumns.Of(Head + "output O1 : t = Sum(G.V) + Count(H);", NumericMode.Strict, isLibrary: false);

        Assert.NotNull(tables);
        Assert.Equal("V", Assert.Single(tables["t2"]!));
        Assert.Null(tables["T3"]);
    }

    /// <summary>A text with a mistake may have lost a part of its reads. Mutation: without the look at the diagnostics - red.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("rows from T1; table G = T2; output O1 : t = Sum(G.V")]
    [InlineData("rows from T1; table G = T2; output O1 : t = Sum(G.V) + nowhere;")]
    public void A_text_that_cannot_be_read_says_nothing(string text)
        => Assert.Null(ScriptTableColumns.Of(text, NumericMode.Strict, isLibrary: false));

    /// <summary>A library is not looked for: its functions get their values from the script, which is read as it is.</summary>
    [Fact]
    public void A_library_that_is_imported_hides_nothing()
    {
        var tables = ScriptTableColumns.Of(
            "import LIB;\nrows from T1;\ntable G = T2;\noutput O1 : t = Sum(G.V) + LIB.half(Sum(G.W));", NumericMode.Strict, isLibrary: false);

        Assert.Equal("V,W", string.Join(',', tables!["T2"]!.Order(StringComparer.Ordinal)));
    }

    /// <summary>
    /// The same for a value of the library: that it is not known here hides no column. Mutation: a value of a library that is not looked for reported as a
    /// wrong access - red, the text says nothing then.
    /// </summary>
    /// <param name="value">What the script takes from the library.</param>
    [Theory]
    [InlineData("LIB.Rate")]
    [InlineData("LIB.Rates[\"a\"]")]
    [InlineData("LIB.Rates[Sum(G.W)]")]
    public void A_value_of_a_library_hides_nothing(string value)
    {
        var tables = ScriptTableColumns.Of(
            $"import LIB;\nrows from T1;\ntable G = T2;\noutput O1 : t = Sum(G.V) + Sum(G.W * LIB.Rate) + {value};", NumericMode.Strict, isLibrary: false);

        Assert.Equal("V,W", string.Join(',', tables!["T2"]!.Order(StringComparer.Ordinal)));
    }

    /// <summary>Months are kept by table: a read of the same name in another table says nothing about this one. A name taken without a month is not known. A month
    /// named only for a library that is not known here counts too: without it the months that read it would keep an old number.</summary>
    [Theory]
    [InlineData("Sum(G.V[1]) + Sum(H.V[period.Month])", 1, "1,2,3")]
    [InlineData("Sum(G.V[period.Month]) + Sum(H.V[1])", 1, "1")]
    [InlineData("Sum(G.V[period.Month - 1])", 1, "2")]
    [InlineData("Sum(G.V) + Sum(G.V[period.Month])", 1, "any")]
    [InlineData("Sum(G.V[period.Month]) + Sum(LIB.f(G.V[1]))", 1, "1,2,3")]
    [InlineData("Sum(G.V[period.Month]) + Sum(LIB.Rates[G.V[1]])", 1, "1,2,3")]
    [InlineData("Sum(G.V[period.Month]) + Sum(LIB.Rates[\"a\"][G.V])", 1, "any")]
    public void The_months_a_column_is_taken_for_are_known(string expression, int changed, string calculated)
    {
        var taken = ScriptTableColumns.TakenBy($"import LIB;\n{Head}output O1 : t = {expression};", NumericMode.Strict, isLibrary: false);

        Assert.NotNull(taken);
        Assert.Equal(
            calculated,
            taken.Months["T2"].TryGetValue("V", out var months)
                ? string.Join(',', Enumerable.Range(1, 3).Where(m => months.MayRead(changed, m)))
                : "any");
    }

    /// <summary>
    /// What the text names is known also where a new row may change the number whatever is typed into it; a derived name brings the columns it is made of.
    /// Mutation: the names kept only for a table that is not read whole - red.
    /// </summary>
    [Theory]
    [InlineData("Count(G)", "")]
    [InlineData("Sum(G.V[1]) + Count(G)", "V")]
    [InlineData("Sum(G.V / G.W)", "V,W")]
    [InlineData("Sum(G.V where G.K / G.W > 1)", "K,V,W")]
    [InlineData("Sum(G.Total)", "FlareName,FlareUnit,Pr_Type,PurgePilot_Type,Total,Value")]
    [InlineData("Sum(G.V)", "V")]
    public void The_names_in_the_text_are_known_for_a_table_that_is_read_whole(string expression, string columns)
    {
        var taken = ScriptTableColumns.TakenBy($"{Head}output O1 : t = {expression};", NumericMode.Strict, isLibrary: false);

        Assert.NotNull(taken);
        Assert.Equal(columns, string.Join(',', taken.Named["T2"].Order(StringComparer.Ordinal)));
    }

    private static string ColumnsOf(string expression)
    {
        var tables = ScriptTableColumns.Of($"import LIB;\n{Head}output O1 : t = {expression};", NumericMode.Strict, isLibrary: false);
        Assert.NotNull(tables);
        return tables["T2"] is { } columns ? string.Join(',', columns.Order(StringComparer.Ordinal)) : "any";
    }
}
