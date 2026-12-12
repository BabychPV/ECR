using Ecr.Application.Integration;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// SRC-2 (аудит джерел 2026-12): <see cref="SqlTextScanner.IsSelectOnly"/> — межа D-44 для власного запиту людини (майстер
/// джерела, сутність, потік розрахунку). Сканер мусить бачити оператор так само, як сервер, а де не впевнений — відмовляти.
/// </summary>
/// <remarks>
/// Мутація (доказ): прибрати <c>HasUnsafeCharacters</c> з <see cref="SqlTextScanner.IsSelectOnly"/> — червоніє
/// <see cref="Кінець_рядка_якого_сканер_не_бачить_відмова"/> (коментар <c>--</c> сканер закінчує лише на <c>\n</c>, а сервер,
/// для якого кінцем рядка є й <c>\r</c>, виконав би <c>UPDATE</c>); прибрати <c>IsUnterminated</c> — червоніє
/// <see cref="Незакритий_літерал_імʼя_чи_коментар_відмова"/>; прибрати нові слова з переліку — червоніє
/// <see cref="Оператори_запису_без_крапки_з_комою_відмова"/>.
/// </remarks>
public sealed class SqlTextScannerTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("SELECT 1 --x\rUPDATE t SET a = 1")]
    [InlineData("SELECT 1 --x\u0085UPDATE t SET a = 1")]
    [InlineData("SELECT 1 --x\u2028UPDATE t SET a = 1")]
    [InlineData("SELECT 1 --x\u2029UPDATE t SET a = 1")]
    [InlineData("SELECT 1 --x\vUPDATE t SET a = 1")]
    [InlineData("SELECT 1 --x\fUPDATE t SET a = 1")]
    [InlineData("SELECT 1 --x\0UPDATE t SET a = 1")]
    [InlineData("SELECT 1\r")]
    [InlineData("SELECT \u200B1")]
    [InlineData("SELECT \uFEFF1")]
    [InlineData("SELECT 'a\u202E' AS x")]
    [InlineData("SELECT \u001B[0m 1")]
    public void Кінець_рядка_якого_сканер_не_бачить_відмова(string text)
        => Assert.False(SqlTextScanner.IsSelectOnly(text));

    /// <summary>Звичайні переноси (<c>\r\n</c>, <c>\n</c>) і табуляція — легітимні: так пишуть запити в редакторі.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("SELECT ID AS EFID,\r\n\tStartTime\r\nFROM [Master].[Category].[V] -- коментар\r\nWHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID\nFROM [Master].[Category].[V]\n-- кінець")]
    [InlineData("SELECT * FROM [Master].[Element].[Attribute] WHERE Path = N'\\Plant\\Unit 1\\'")]
    [InlineData("SELECT 'a\\'' DELETE FROM t --' AS x")]
    [InlineData("SELECT [a]]DELETE] FROM [Master].[Category].[V]")]
    [InlineData("SELECT \"a\"\"DELETE\" FROM [Master].[Category].[V]")]
    [InlineData("SELECT ';' AS x FROM [Master].[Category].[V];")]
    [InlineData("SELECT x FROM [Master].[Category].[V] ORDER BY x OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY")]
    [InlineData("SELECT Sender, Received, Enabled FROM [Master].[Category].[V]")]
    [InlineData("SELECT 1 -- кінцевий коментар без переносу")]
    // Коментар розділяє лексеми і в сервера: DEL/**/ETE — два імені, а не DELETE (сканер так само ставить пробіл).
    [InlineData("SELECT DEL/**/ETE FROM [Master].[Category].[V]")]
    public void Легітимні_запити_PI_SQL_проходять(string text)
        => Assert.True(SqlTextScanner.IsSelectOnly(text));

    /// <summary>
    /// ⚠ Зворотна коса — не екранування ні в T-SQL, ні в RTQP: <c>'a\''</c> — літерал <c>a\'</c>, і сервер бачить той самий
    /// один літерал (рядок вище в <see cref="Легітимні_запити_PI_SQL_проходять"/>). Відмова на <c>\</c> зламала б шляхи AF
    /// (<c>'\Plant\Unit'</c>), тож її немає навмисно.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("SELECT 'abc")]
    [InlineData("SELECT [abc FROM t")]
    [InlineData("SELECT \"abc FROM t")]
    [InlineData("SELECT 1 /* DELETE FROM t")]
    public void Незакритий_літерал_імʼя_чи_коментар_відмова(string text)
        => Assert.False(SqlTextScanner.IsSelectOnly(text));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("SELECT 1 /* a /* b */ DELETE FROM t */")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1 EXEC sp_who")]
    [InlineData("SELECT 1 exec('x')")]
    [InlineData("SELECT 1 EXECUTE AS LOGIN = 'sa'")]
    [InlineData("SELECT * INTO dbo.Copy FROM t")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 's', 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENQUERY(L, 'SELECT 1')")]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI', 'x').db.dbo.t")]
    [InlineData("SELECT * FROM OPENXML(@h, '/x')")]
    [InlineData("SELECT 1 {call sp_who}")]
    public void Наявні_правила_тримаються(string text)
        => Assert.False(SqlTextScanner.IsSelectOnly(text));

    /// <summary>
    /// Оператори T-SQL, що пишуть, і після <c>SELECT …</c> без <c>;</c>: <c>WRITETEXT</c>/<c>UPDATETEXT</c> (запис у
    /// text/image), <c>RECEIVE</c>/<c>SEND</c>/<c>… CONVERSATION</c> (черги Service Broker — <c>RECEIVE</c> вилучає
    /// повідомлення), <c>DISABLE</c>/<c>ENABLE TRIGGER</c>, <c>NEXT VALUE FOR</c> (зсуває послідовність), <c>SETUSER</c>/<c>REVERT</c>.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("SELECT 1 WRITETEXT t.c @p 'x'")]
    [InlineData("SELECT 1 UPDATETEXT t.c @p 0 NULL 'x'")]
    [InlineData("SELECT 1 RECEIVE TOP (1) * FROM q")]
    [InlineData("SELECT 1 SEND ON CONVERSATION @h (N'x')")]
    [InlineData("SELECT 1 END CONVERSATION @h")]
    [InlineData("SELECT 1 DISABLE TRIGGER tr ON t")]
    [InlineData("SELECT 1 ENABLE TRIGGER tr ON t")]
    [InlineData("SELECT NEXT VALUE FOR dbo.Seq")]
    [InlineData("SELECT NEXT\r\nVALUE  FOR dbo.Seq")]
    [InlineData("SELECT 1 SETUSER 'x'")]
    [InlineData("SELECT 1 REVERT")]
    public void Оператори_запису_без_крапки_з_комою_відмова(string text)
        => Assert.False(SqlTextScanner.IsSelectOnly(text));
}
