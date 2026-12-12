using Ecr.Application.Common;
using Xunit;

// Не `Tests.Common`: такий простір імен затінює `Common.ICurrentUser` в інших тестах.
namespace Ecr.Application.Tests.Csv;

/// <summary>Спільний розбір CSV (RFC 4180): дзеркало <see cref="CsvFormat"/>.</summary>
public sealed class CsvReaderTests
{
    [Fact]
    public void Поле_в_лапках_зберігає_кому_і_подвоєні_лапки()
    {
        var rows = CsvReader.Parse("\"a,b\",\"say \"\"hi\"\"\"");

        Assert.Equal(["a,b", "say \"hi\""], Assert.Single(rows));
    }

    [Fact]
    public void Перенос_рядка_в_лапках_лишається_в_полі()
    {
        var rows = CsvReader.Parse("\"l1\r\nl2\",x\n\"l3\nl4\",y");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["l1\r\nl2", "x"], rows[0]);
        Assert.Equal(["l3\nl4", "y"], rows[1]);
    }

    [Theory]
    [InlineData("a,b\r\nc,d\r\n")]
    [InlineData("a,b\nc,d\n")]
    [InlineData("a,b\rc,d")]
    public void CRLF_LF_і_CR_однаково_розділяють_записи(string text)
    {
        var rows = CsvReader.Parse(text);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["a", "b"], rows[0]);
        Assert.Equal(["c", "d"], rows[1]);
    }

    [Fact]
    public void BOM_на_початку_не_потрапляє_в_перше_поле()
    {
        var rows = CsvReader.Parse("﻿key,value");

        Assert.Equal(["key", "value"], Assert.Single(rows));
    }

    [Fact]
    public void Порожні_поля_зберігаються_на_своїх_місцях()
    {
        var rows = CsvReader.Parse(",x,,\"\"");

        Assert.Equal(["", "x", "", ""], Assert.Single(rows));
    }

    [Fact]
    public void Лапка_всередині_незакавиченого_поля_літерал()
    {
        // L5-11: `Труба 2"` не відкриває режим лапок — інакше решта файлу з'їдалась би в одне поле.
        var rows = CsvReader.Parse("code,name\r\nA1,Труба 2\"\r\nA2,Кран\r\n");

        Assert.Equal(3, rows.Count);
        Assert.Equal(["A1", "Труба 2\""], rows[1]);
        Assert.Equal(["A2", "Кран"], rows[2]);
    }

    [Fact]
    public void Незакрита_лапка_помилка()
    {
        var ex = Assert.Throws<FormatException>(() => CsvReader.Parse("code,name\r\nA1,\"Труба\r\nA2,Кран\r\n"));

        Assert.Contains("лапка", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Порожній_текст_дає_нуль_записів()
        => Assert.Empty(CsvReader.Parse(string.Empty));

    [Theory]
    [InlineData("'=1+1", "=1+1")]
    [InlineData("'+1", "+1")]
    [InlineData("'-1", "-1")]
    [InlineData("'@SUM(A1)", "@SUM(A1)")]
    [InlineData("'\tx", "\tx")]
    [InlineData("'\rx", "\rx")]
    [InlineData("'abc", "'abc")]
    [InlineData("'", "'")]
    [InlineData("it's", "it's")]
    [InlineData("=1", "=1")]
    public void UnescapeFormula_знімає_апостроф_лише_перед_формулою(string raw, string expected)
        => Assert.Equal(expected, CsvReader.UnescapeFormula(raw));

    [Theory]
    [InlineData("=1+1")]
    [InlineData("say \"hi\", l1\r\nl2")]
    [InlineData("\tx")]
    [InlineData("x;=1+1")]
    [InlineData("a\t=1")]
    [InlineData("l1\r\n=1")]
    [InlineData("x; -1")]
    [InlineData("x;\"=1\"")]
    [InlineData("x;'=1")]
    [InlineData("x;''=1")]
    [InlineData("'=1")]
    [InlineData(" =1")]
    [InlineData("\t=1;-2\n+3")]
    [InlineData("a;b")]
    [InlineData("it's; ok")]
    [InlineData("-1")]
    public void Формат_і_розбір_взаємно_обернені(string raw)
    {
        var rows = CsvReader.Parse(CsvFormat.Field(raw) + ",z");

        Assert.Equal(raw, CsvReader.UnescapeFormula(Assert.Single(rows)[0]));
    }
}
