using Xunit;

namespace Ecr.Scripting.Tests;

/// <summary>✎ integ-ms-script-rules: поля, обов'язкові на кожному шляху до виходу (вимога може блокувати).</summary>
public sealed class ScriptRequiredReadsTests
{
    private static string[] Required(string body)
    {
        var c = T.WithRows(body);
        Assert.True(c.Diagnostics.Count == 0, T.Describe(c));
        return [.. ScriptRequiredReads.Unconditional(c.Script!).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void Поле_у_виході_обовязкове()
        => Assert.Equal(["A"], Required("output O : t = row.A * 2;"));

    [Fact]
    public void Поле_через_змінну_яку_читає_вихід_обовязкове()
        => Assert.Equal(["A", "B"], Required("var g = row.A + row.B;\noutput O : t = g * 2;"));

    [Fact]
    public void Змінна_яку_не_читає_жоден_вихід_нічого_не_вимагає()
        => Assert.Equal(["A"], Required("var unused = row.B;\noutput O : t = row.A;"));

    [Fact]
    public void Необовязкове_звернення_не_вимагає()
        => Assert.Empty(Required("output O : t = row.A? * 2;"));

    [Fact]
    public void Гілки_if_не_вимагають_умова_вимагає()
        => Assert.Equal(["K"], Required("if (row.K == \"Gas\") {\n  output O : t = row.A;\n} else {\n  output O : t = row.B;\n}"));

    [Fact]
    public void Тернарний_оператор_вимагає_лише_умову()
        => Assert.Equal(["K"], Required("output O : t = row.K == \"Gas\" ? row.A : row.B;"));

    [Fact]
    public void Після_reject_поля_умовні()
        => Assert.Equal(["K"], Required("reject when row.K == \"x\";\noutput O : t = row.A;"));

    [Fact]
    public void Права_частина_логічного_і_умовна()
        => Assert.Equal(["K"], Required("output O : t = row.K == \"x\" && row.A > 0 ? 1 : 0;"));
}
