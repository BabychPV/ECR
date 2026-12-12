using Ecr.Application.Audit;
using Ecr.Application.Common;
using Xunit;

namespace Ecr.Application.Tests.Audit;

/// <summary>`BE-16`: поле CSV за RFC 4180 і захист від формул.</summary>
public sealed class CsvFormatTests
{
    [Theory]
    [Trait("Directive", "BE-16")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+1", "'+1")]
    [InlineData("-1", "'-1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tx", "\"'\tx\"")]
    [InlineData("\rx", "\"'\rx\"")]
    [InlineData("a=b", "a=b")]
    public void Значення_що_починається_з_формули_стає_текстом(string raw, string expected)
        => Assert.Equal(expected, CsvFormat.Field(raw));

    [Theory]
    [Trait("Directive", "BE-16")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("l1\r\nl2", "\"l1\r\nl2\"")]
    [InlineData("l1\nl2", "\"l1\nl2\"")]
    [InlineData("plain", "plain")]
    [InlineData(null, "")]
    public void Кома_лапки_й_переноси_беруться_в_лапки(string? raw, string expected)
        => Assert.Equal(expected, CsvFormat.Field(raw));

    /// <summary>
    /// CNT-2 (аудит 2026-12): у ru/uk/kk-Excel роздільник списку — <c>;</c>, і CSV із комами він ділить за <c>;</c>
    /// БУДЬ-ДЕ в рядку, не зважаючи на лапки RFC (лапка посеред поля — літерал). Шматок після <c>;</c> (TAB, переносу)
    /// — початок нової комірки, і формула в ньому виконувалась. Тепер тригер після такого роздільника (через пробіли,
    /// лапки й апострофи) теж дістає <c>'</c>, а поле з <c>;</c> чи TAB береться в лапки.
    /// </summary>
    [Theory]
    [Trait("Finding", "CNT-2")]
    [InlineData("x;=1+1", "\"x;'=1+1\"")]
    [InlineData("a\t=1", "\"a\t'=1\"")]
    [InlineData("l1\n=1", "\"l1\n'=1\"")]
    [InlineData("l1\r\n@SUM(A1)", "\"l1\r\n'@SUM(A1)\"")]
    [InlineData("x; -1", "\"x;' -1\"")]
    [InlineData("x;\"=1\"", "\"x;'\"\"=1\"\"\"")]
    [InlineData("x;;+1", "\"x;;'+1\"")]
    [InlineData("a;b", "\"a;b\"")]
    [InlineData("a\tb", "\"a\tb\"")]
    [InlineData("x;'abc", "\"x;'abc\"")]
    [InlineData(" =1", "' =1")]
    [InlineData("'=1", "''=1")]
    [InlineData("it's", "it's")]
    public void Тригер_після_крапки_з_комою_TAB_і_переносу_теж_стає_текстом(string raw, string expected)
        => Assert.Equal(expected, CsvFormat.Field(raw));

    [Fact]
    [Trait("Directive", "BE-16")]
    public void Рядок_закінчується_CRLF_а_стеля_за_замовчуванням_сто_тисяч()
    {
        Assert.Equal("a,,\"b,c\"\r\n", CsvFormat.Row("a", null, "b,c"));

        // Число — вимога, не похідна від константи.
        Assert.Equal(100_000, ExportStructureChangesHandler.DefaultMaxRows);
    }
}
