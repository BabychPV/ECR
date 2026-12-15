// tests/Ecr.Infrastructure.Tests/Persistence/CampaignSummaryQueryShapeTests.cs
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
/// ⚡ fx-campaign-summary-perf: «не подано за місяцями» календаря періодів (<c>GET /projects/{id}/periods?withSheetCounts=true</c>,
/// <see cref="CampaignSummaryStore.NotSubmittedSheetsByPeriodAsync"/>). Запит мав версію періоду
/// (<c>doc.fn_VersionOf</c>/<c>doc.fn_TemplateVersionOf</c>) у приєднанні «без подання» і двічі — правило
/// <see cref="PeriodSheetScope"/> (умова рядка, стан), кожне по дві гілки; SQL Server вбудовує функції в кожне місце: на копії
/// live (LANDUI2026: 10 документів, 29 рядків складу, 12 періодів) — ~64 с CPU на виклик. Сторож форми SQL (детермінований,
/// без таймінгу): версія — раз на (проєкт, шаблон, період) у табличну змінну, правило аркуша стану — один раз на рядок.
/// </summary>
/// <remarks>
/// ⛔ Мутація: повернути в <c>NotSubmittedByPeriodTemplate</c> виклик функцій версії в приєднанні <c>nv</c> або
/// <c>PeriodSheetScope.SqlStateSheetDefId</c> замість табличної змінної — червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class CampaignSummaryQueryShapeTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Не_подано_за_місяцями_версія_періоду_раз_а_правило_аркуша_стану_один_раз_на_рядок()
    {
        var ct = CancellationToken.None;
        var chain = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: ct);
        var recorder = new SqlTextRecorder();
        await using var db = sql.CreateContext(recorder);
        db.DocumentSheets.Add(new DocumentSheet(chain.DocumentId, chain.SheetDefId));
        await db.SaveChangesAsync(ct);

        var calendar = await new CampaignSummaryStore(db).NotSubmittedSheetsByPeriodAsync(chain.ProjectId, ct);

        // Рядок складу без стану — не поданий у періоді будівника: запит працює над непорожнім набором.
        Assert.True(calendar[chain.PeriodKey.Value] >= 1);

        var text = Assert.Single(recorder.Commands, c => c.Contains("doc.SheetPeriodWaiver", StringComparison.Ordinal));

        // Версія періоду — один вираз (наповнення табличної змінної), а не вбудована функція в кожне порівняння.
        Assert.Single(Regex.Matches(text, @"doc\.fn_TemplateVersionOf\("));
        Assert.Single(Regex.Matches(text, @"doc\.fn_VersionOf\("));

        // Правило «під яким аркушем живе стан» — один раз на рядок складу × період.
        Assert.Single(Regex.Matches(text, @"cfg\.SheetDef pss_own"));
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
