// tests/Ecr.Infrastructure.Tests/Persistence/ArchiveReadinessQueryShapeTests.cs
using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ⚡ fx-archive-readiness-perf: готовність року до архіву (<c>GET /projects/{id}/archive-readiness</c>). Запит аркушів×періодів
/// мав версію періоду (<c>doc.fn_VersionOf</c>/<c>doc.fn_TemplateVersionOf</c>) у приєднанні «без подання» і тричі —
/// правило <see cref="PeriodSheetScope"/> (умова рядка, аркуш, стан), кожне по дві гілки. SQL Server вбудовує обидві функції
/// в кожне місце: на копії live (LANDUI2026: 10 документів, 29 рядків складу, 12 періодів) — ~82 с CPU на виклик при
/// ~30 тис. логічних читань. Сторож форми SQL (детермінований, без таймінгу): версія — раз на (проєкт, шаблон, період) у
/// табличну змінну, правило аркуша стану — один раз на рядок.
/// </summary>
/// <remarks>
/// ⛔ Мутація: повернути в <c>ArchiveReadinessStore.SheetsTemplate</c> виклик функцій версії в приєднанні <c>nv</c> або
/// <c>PeriodSheetScope.SqlStateSheetDefId</c> замість табличної змінної — червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchiveReadinessQueryShapeTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Версія_періоду_рахується_раз_а_правило_аркуша_стану_один_раз_на_рядок()
    {
        var ct = CancellationToken.None;
        var chain = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: ct);
        var recorder = new SqlTextRecorder();
        await using var db = sql.CreateContext(recorder);
        db.DocumentSheets.Add(new DocumentSheet(chain.DocumentId, chain.SheetDefId));
        await db.SaveChangesAsync(ct);
        var store = new ArchiveReadinessStore(db);

        var data = await store.ReadAsync(chain.ProjectId, DateTime.UtcNow, ct);
        var states = await store.DocumentSheetStatesAsync(chain.ProjectId, chain.DocumentId, ct);

        // Рядок складу без стану — не поданий: обидва запити працюють над непорожнім набором.
        Assert.Contains(data.Sheets, s => s.DocumentId == chain.DocumentId);
        Assert.NotEmpty(states);

        var sheetQueries = recorder.Commands.Where(c => c.Contains("doc.SheetPeriodWaiver", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, sheetQueries.Count);
        foreach (var text in sheetQueries)
        {
            // Версія періоду — один вираз (наповнення табличної змінної), а не вбудована функція в кожне порівняння.
            Assert.Single(Regex.Matches(text, @"doc\.fn_TemplateVersionOf\("));
            Assert.Single(Regex.Matches(text, @"doc\.fn_VersionOf\("));

            // Правило «під яким аркушем живе стан» — один раз на рядок складу × період (умова, аркуш і стан беруть його значення).
            Assert.Single(Regex.Matches(text, @"cfg\.SheetDef pss_own"));
        }
    }

    /// <summary>Тексти команд контексту.</summary>
    private sealed class SqlTextRecorder : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
