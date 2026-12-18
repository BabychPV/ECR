using Xunit;

namespace Ecr.Scripting.Tests;

/// <summary>✎ integ-ms-script-rules: умова <c>where</c> → правила рядків (форма колишніх формульних правил).</summary>
public sealed class MatchRulesTests
{
    private static MatchNode? Where(string condition)
    {
        var c = T.Compile($"rows from T1 where {condition};\noutput O : t = 1;");
        Assert.True(c.Diagnostics.Count == 0, T.Describe(c));
        return Assert.Single(c.Script!.Rows).Where;
    }

    private static string[] Terms(MatchRuleSet set)
        => [.. set.Terms.Select(t => string.Join(" & ", t.Atoms.Select(a => a.Column + "=" + a.Value switch
        {
            MatchValue.Text x => x.Value,
            MatchValue.Entry e => $"{e.RegistryCode}:{e.EntryCode}",
            _ => "?",
        })))];

    [Fact]
    public void Без_where_один_порожній_терм_усі_рядки()
    {
        var set = MatchRules.Derive(null);
        Assert.True(set.Recognized);
        Assert.Equal([""], Terms(set));
        Assert.Equal(string.Empty, set.Text);
    }

    [Fact]
    public void Рівність_дає_один_терм_і_текст_мовою_скрипта()
    {
        var set = MatchRules.Derive(Where("row.KIND == \"Gas\""));
        Assert.True(set.Recognized);
        Assert.Equal(["KIND=Gas"], Terms(set));
        Assert.Equal("row.KIND == \"Gas\"", set.Text);
    }

    [Fact]
    public void In_розкладається_на_терм_на_значення()
    {
        var set = MatchRules.Derive(Where("row.KIND in (\"Gas\", \"Oil\", \"Gas\")"));
        Assert.True(set.Recognized);
        Assert.Equal(["KIND=Gas", "KIND=Oil"], Terms(set));
    }

    [Fact]
    public void І_над_або_дає_декартів_добуток()
    {
        var set = MatchRules.Derive(Where("row.A == \"1\" && (row.B == \"x\" || row.B == \"y\")"));
        Assert.True(set.Recognized);
        Assert.Equal(["A=1 & B=x", "A=1 & B=y"], Terms(set));
    }

    [Fact]
    public void Суперечливий_терм_випадає()
    {
        var set = MatchRules.Derive(Where("row.A in (\"1\", \"2\") && row.A == \"1\""));
        Assert.True(set.Recognized);
        Assert.Equal(["A=1"], Terms(set));
    }

    [Fact]
    public void Запис_довідника_лишається_записом()
    {
        var set = MatchRules.Derive(Where("row.FUEL == entry(\"LAND_FUEL\", \"Gasoline\")"));
        Assert.True(set.Recognized);
        Assert.Equal(["FUEL=LAND_FUEL:Gasoline"], Terms(set));
    }

    [Theory]
    [InlineData("row.KIND != \"Gas\"")]
    [InlineData("!(row.KIND == \"Gas\")")]
    [InlineData("row.KIND == null")]
    [InlineData("row.key == \"S3_9\"")]
    [InlineData("row.A == \"1\" || row.KIND != \"Gas\"")]
    public void Невиражене_рівностями_нерозпізнане_без_термів_але_з_текстом(string condition)
    {
        var set = MatchRules.Derive(Where(condition));
        Assert.False(set.Recognized);
        Assert.Empty(set.Terms);
        Assert.NotEmpty(set.Text);
    }

    [Fact]
    public void Забагато_комбінацій_нерозпізнано()
    {
        var a = string.Join(", ", Enumerable.Range(0, 20).Select(i => $"\"a{i}\""));
        var b = string.Join(", ", Enumerable.Range(0, 20).Select(i => $"\"b{i}\""));
        var set = MatchRules.Derive(Where($"row.A in ({a}) && row.B in ({b})"));
        Assert.False(set.Recognized);
    }

    /// <summary>Терми збігаються з рядком рівно тоді, коли збігається умова (обчислювач рядків — еталон).</summary>
    [Theory]
    [InlineData("row.A == \"1\" && (row.B == \"x\" || row.B in (\"y\", \"z\"))")]
    [InlineData("(row.A == \"1\" || row.A == \"2\") && (row.B == \"x\" || row.C == \"k\")")]
    [InlineData("row.A in (\"1\", \"2\") && row.A in (\"2\", \"3\")")]
    public void Терми_рівносильні_умові_на_всіх_рядках(string condition)
    {
        var where = Where(condition)!;
        var set = MatchRules.Derive(where);
        Assert.True(set.Recognized);
        string?[] a = [null, "1", "2", "3"];
        string?[] b = [null, "x", "y", "z"];
        string?[] c = [null, "k", "m"];
        foreach (var av in a)
        {
            foreach (var bv in b)
            {
                foreach (var cv in c)
                {
                    var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["A"] = av, ["B"] = bv, ["C"] = cv };
                    var expected = MatchEvaluator.Evaluate(where, col => row.GetValueOrDefault(col), (_, _) => null);
                    var actual = set.Terms.Any(t => t.Atoms.All(x => x.Value is MatchValue.Text text && row.GetValueOrDefault(x.Column) == text.Value));
                    Assert.True(expected == actual, $"{condition}: A={av} B={bv} C={cv}");
                }
            }
        }
    }
}
