// tests/Ecr.Infrastructure.Tests/Persistence/PeriodSheetRuleTests.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ B2 L1: <see cref="PeriodSheetRule.StateOf"/> — позначка правила <see cref="PeriodSheetScope"/> у довільних запитах EF; перед
/// виконанням її підставляє <see cref="PeriodSheetRule.Expand{T}"/>. Поведінку на даних доводять API-тести
/// <c>DocumentVersionMigrationTests.FromMonthSheetStates</c> (стан старого періоду в переліку/картці/зведеннях) і
/// <c>PeriodSheetScopeTests</c> (саме правило); тут — механіка підстановки й переклад у SQL.
/// </summary>
/// <remarks>
/// Мутаційні докази: з <c>Expander.VisitMethodCall</c> прибрати підстановку — червоніють усі три тести; у <c>StateOf</c> замінити
/// виняток на <c>null</c> — червоніє перший.
/// </remarks>
[Collection("SqlServer")]
public sealed class PeriodSheetRuleTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public void Позначка_без_Expand_кидає_виняток_а_не_віддає_хибний_стан()
    {
        var sheet = new DocumentSheet(1, 1);

        Assert.Throws<InvalidOperationException>(() => PeriodSheetRule.StateOf(sheet, 202601));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Expand_підставляє_правило_на_місце_позначки_і_запит_виконується_на_SQL_Server()
    {
        await using var db = sql.CreateContext();

        var query = db.DocumentSheets
            .Where(s => s.Id < 0 && PeriodSheetRule.StateOf(s, 202603) != null)
            .Expand(db);
        var text = query.ToQueryString();
        Assert.Contains("fn_VersionOf", text, StringComparison.Ordinal);
        Assert.Contains("fn_TemplateVersionOf", text, StringComparison.Ordinal);
        Assert.Empty(await query.ToListAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Expand_працює_у_проекції_і_з_періодом_із_колонки_вкладеного_запиту()
    {
        await using var db = sql.CreateContext();
        var periods = db.Periods.Where(p => p.ProjectId < 0);

        // Проекція (анонімний тип) і період — колонка іншого запиту: так написані смуга року й фільтр стану.
        var projected = db.DocumentSheets
            .Where(s => s.Id < 0)
            .Select(s => new { s.Id, State = PeriodSheetRule.StateOf(s, 202601) })
            .Expand(db);
        Assert.Empty(await projected.ToListAsync());

        var nested = db.Documents
            .Where(d => d.Id < 0 && db.DocumentSheets.Any(s => s.DocumentId == d.Id
                && periods.Any(p => p.ProjectId == d.ProjectId && PeriodSheetRule.StateOf(s, p.PeriodKeyValue) != null)))
            .Expand(db);
        Assert.Empty(await nested.ToListAsync());
    }
}
