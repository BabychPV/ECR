// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.AdminClosedMonth.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ P-1201-LIMITS (рішення людини 01.12): правка АДМІНІСТРАТОРА в закритому місяці сама перераховує методології цього місяця —
/// наскрізно через HTTP, справжню чергу й SQL Server; решта закритих місяців і правила звичайного користувача — ті самі.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <remarks>
    /// Мутації (локально): (1) <c>PatchCellsHandler</c> — насіння без позначки (<c>RecalculationSeed.Stamp</c>); (2)
    /// <c>AdminBypassJournal.Clear</c> чистить і закриті періоди; (3) <c>FormulaRecalculationJob</c> не передає
    /// <c>AdminClosedPeriods</c>; (4) <c>CalculationTrigger</c> — payload без <c>AdminClosedPeriods</c>; (5) там само закритий
    /// відмовляє й адміністраторові; (6) <c>UnitOfWork.BypassedClosedPeriod</c> = <c>false</c> — число лишається 20, червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task Правка_адміністратора_в_закритому_місяці_сама_перераховує_лише_цей_місяць()
    {
        const int other = 209909;
        var s = await ArrangeAsync(209910, ["OUT_A"], [("gas", 10m), ("gas", 5m)]).ConfigureAwait(true);
        var otherInstance = await s.Builder.AddPeriodInstanceAsync(s.Document, new PeriodKey(other)).ConfigureAwait(true);

        // ✎ Огляд B26: інший закритий місяць має ВХІДНІ дані (інакше «не рахувався» ніколи не міг би впасти): помилково
        // порахований, він дав би прогін і результат OUT_A.
        await using (var seed = s.Builder.CreateContext())
        {
            var columns = await seed.ColumnDefs.AsNoTracking()
                .Where(c => s.Document.ColumnDefIds.Contains(c.Id))
                .OrderBy(c => c.Ordinal)
                .ToListAsync().ConfigureAwait(true);
            for (var i = 0; i < otherInstance.RowIds.Count; i++)
            {
                seed.CellValues.Add(new CellValue(
                    new CellAddress(otherInstance.PeriodKey, otherInstance.RowIds[i], columns[0].Id),
                    s.Document.TableDefId, new CellValueData { ValueString = "gas" }));
                seed.CellValues.Add(new CellValue(
                    new CellAddress(otherInstance.PeriodKey, otherInstance.RowIds[i], columns[1].Id),
                    s.Document.TableDefId, new CellValueData { ValueNumeric = 7m }));
            }

            await seed.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        var a = await CreateScriptVersionAsync(u.Author, "A").ConfigureAwait(true);
        await SaveTextAsync(u.Author, a, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, a, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, a).ConfigureAwait(true);

        // Template batch AC-3 (D-614): the publish queues the recalculation of the version's range for this document — let it
        // finish first, so every job checked below is one this test's own steps caused.
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(20m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));

        await using (var db = s.Builder.CreateContext())
        {
            var now = DateTime.UtcNow;
            foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Document.ProjectId).ToListAsync().ConfigureAwait(true))
            {
                if (period.State == PeriodState.Scheduled)
                {
                    period.AdvanceTo(PeriodState.Open, now);
                }

                period.AdvanceTo(PeriodState.Closed, now);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        // Звичайний користувач: ні правки, ні перерахунку.
        using (var denied = await PatchRawAsync(u.Worker, s, 0, 77m).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        Assert.Empty(await AutoJobsAsync(s, s.PeriodKey).ConfigureAwait(true));

        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);

        // ✎ P-1204-ISSUES-ONE-SOURCE (C2): збережена перевірка місяця ДО правки — після автоперерахунку її має замінити тиха.
        using (var validated = await u.Worker.PostAsJsonAsync(
                   new Uri($"/api/v1/documents/{s.Document.DocumentId}/validate", UriKind.Relative), new { periodKey = s.PeriodKey })
               .ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.OK, validated.StatusCode);
        }

        // Template batch AC-3: the publish above recalculated its range, the other month included (it was open then) — the edit
        // must add no run of it, so the count is taken right before the edit.
        int otherRunsBefore;
        await using (var db = s.Builder.CreateContext())
        {
            otherRunsBefore = await db.CalculationRuns.AsNoTracking()
                .CountAsync(r => r.DocumentId == s.Document.DocumentId && r.PeriodKey == other).ConfigureAwait(true);
        }

        var editedAt = DateTime.UtcNow;
        await PatchCellAsync(app, admin, s, rowIndex: 0, 30m).ConfigureAwait(true);

        // Жодного ручного перерахунку: число методології оновлюється саме (вікно злиття правок — 20 с).
        var until = DateTime.UtcNow + Deadline;
        while (await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true) != 60m && DateTime.UtcNow < until)
        {
            await Task.Delay(500).ConfigureAwait(true);
        }

        Assert.Equal(60m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
        var results = await ResultsAsync(u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["OUT_A|60", "OUT_A|10"], results.Select(r => FormattableString.Invariant($"{r.Output}|{r.Value:0.####}")).ToArray());
        Assert.All(results, r => Assert.False(r.Stale));

        // Журнал: системна задача правки (ціль «-auto» цього місяця), успішна; обхід закриття — подія самої правки.
        List<(string State, int? CreatedBy)> jobs = [];
        while (DateTime.UtcNow < until)
        {
            jobs = await AutoJobsAsync(s, s.PeriodKey).ConfigureAwait(true);
            if (jobs.TrueForAll(j => j.State is not ("Queued" or "Running")))
            {
                break;
            }

            await Task.Delay(200).ConfigureAwait(true);
        }

        Assert.Equal(("Succeeded", (int?)null), Assert.Single(jobs));
        await using (var db = s.Builder.CreateContext())
        {
            // ✎ P-1204-ISSUES-ONE-SOURCE (C2): тиха перевірка саме перерахованого місяця — новий підсумок після правки, без кнопки
            // (огляд MED-4b: окремою задачею після прогону, тож чекаємо її в межах того самого дедлайну).
            DateTime? latest = null;
            while (DateTime.UtcNow < until)
            {
                latest = await db.ValidationResults.AsNoTracking()
                    .Where(v => v.DocumentId == s.Document.DocumentId && v.PeriodKey == s.PeriodKey)
                    .MaxAsync(v => (DateTime?)v.RunAt).ConfigureAwait(true);
                if (latest > editedAt)
                {
                    break;
                }

                await Task.Delay(200).ConfigureAwait(true);
            }

            Assert.True(latest > editedAt, $"Остання перевірка {latest:O} не новіша за правку {editedAt:O}.");

            var details = await db.Database
                .SqlQuery<string>($"SELECT DetailsJson AS Value FROM aud.SecurityEvent WHERE EventType = {AdminBypassRecorder.EventType} AND DetailsJson LIKE {"%\"projectId\":" + s.Document.ProjectId.ToString(CultureInfo.InvariantCulture) + ",%"}")
                .ToListAsync().ConfigureAwait(true);
            Assert.Contains(details, d => d.Contains("ClosedPeriod", StringComparison.Ordinal)
                                          && d.Contains(s.PeriodKey.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));

            // Інший закритий місяць того самого документа не рахувався (правкою: жодного нового прогону).
            Assert.Equal(otherRunsBefore, await db.CalculationRuns.AsNoTracking()
                .CountAsync(r => r.DocumentId == s.Document.DocumentId && r.PeriodKey == other).ConfigureAwait(true));
        }

        Assert.Empty(await AutoJobsAsync(s, other).ConfigureAwait(true));

        // Чип і позначка «застаріло» узгоджені одразу: місяць більше не «застарілий, перерахувати не можна».
        var status = await JsonAsync(
            await u.Worker.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/calc-status?periodKey={s.PeriodKey}", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        Assert.Empty(status.GetProperty("staleMonths").EnumerateArray());
        Assert.False(status.GetProperty("resultsStale").GetBoolean(), status.ToString());
        Assert.Empty(status.GetProperty("activeJobs").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastFailure").ValueKind);
    }

    /// <summary>
    /// Waits until no recalculation job of the stand's document is queued or running — by the same view the test asserts at
    /// its end (calc-status activeJobs: it also lists the debounced per-period cascade jobs of the Quartz queue, whose rows
    /// carry the target in the job id, not in TargetKey) and by the job rows of the document. A publish leaves its parts to the dispatcher
    /// of <c>itg.RecalcOutbox</c>: they are read before the jobs, so a part that becomes a job meanwhile is seen as one of the two.
    /// Only a publication of a methodology that writes to a table of this template: one of a test before may wait for minutes, and it is not of this document.
    /// The dispatcher takes the oldest intent of the shared database first, so what is due here is dispatched here, not waited for behind those.
    /// </summary>
    private static async Task DrainDocumentJobsAsync(EcrApiFactory app, HttpClient reader, Stand s)
    {
        var prefix = $"IRecalculationJob~doc{s.Document.DocumentId.ToString(CultureInfo.InvariantCulture)}-";
        var partPrefix = $"doc{s.Document.DocumentId.ToString(CultureInfo.InvariantCulture)}:";
        var until = DateTime.UtcNow + Deadline;
        while (true)
        {
            await using var db = s.Builder.CreateContext();
            var versions = await db.MethodologyVersions.AsNoTracking()
                .Where(v => db.CalculationBindings.Any(b => b.MethodologyId == v.MethodologyId
                    && db.TableDefs.Any(t => t.Id == b.TableDefId
                        && db.SheetDefs.Any(d => d.Id == t.SheetDefId && d.TemplateVersionId == s.Document.TemplateVersionId))))
                .Select(v => v.Id)
                .ToListAsync().ConfigureAwait(false);
            var publications = versions.ConvertAll(id => "version" + id.ToString(CultureInfo.InvariantCulture));
            var waiting = await db.RecalcOutbox.AsNoTracking()
                .Where(i => i.DispatchedAt == null
                            && ((i.Kind == RecalcIntents.MethodologyPublished && publications.Contains(i.DedupKey)) // Not divided into documents yet.
                                || (i.Kind == RecalcIntents.MethodologyDocument && i.DedupKey.StartsWith(partPrefix))))
                .Select(i => new { i.Id, i.DedupKey, i.Attempts, i.AvailableAt, i.ClaimedUntil, i.LastError })
                .ToListAsync().ConfigureAwait(false);
            var parts = waiting.ConvertAll(i => string.Create(
                CultureInfo.InvariantCulture,
                $"intent {i.DedupKey} (attempts {i.Attempts}, due {i.AvailableAt:O}, claimed until {i.ClaimedUntil:O}, error {i.LastError})"));
            foreach (var due in waiting.Where(i => i.Attempts == 0 && i.ClaimedUntil == null && i.AvailableAt <= DateTime.UtcNow))
            {
                await using var scope = app.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IRecalcOutbox>()
                    .DispatchNowAsync(new RecalcIntentRef(due.Id), CancellationToken.None).ConfigureAwait(false);
            }

            var status = await JsonAsync(
                await reader.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Document.DocumentId}/calc-status?periodKey={s.PeriodKey}", UriKind.Relative)).ConfigureAwait(false),
                HttpStatusCode.OK).ConfigureAwait(false);
            var active = status.GetProperty("activeJobs").EnumerateArray().Select(j => j.GetProperty("jobId").GetString()).ToList();
            var live = await db.JobProgresses.AsNoTracking()
                .Where(p => (p.TargetKey!.StartsWith(prefix) || p.JobId.StartsWith(prefix))
                            && (p.State == "Queued" || p.State == "Running"))
                .Select(p => p.JobId)
                .ToListAsync().ConfigureAwait(false);
            if (parts.Count == 0 && active.Count == 0 && live.Count == 0)
            {
                return;
            }

            Assert.True(
                DateTime.UtcNow < until,
                $"Jobs of the document did not finish: {string.Join(", ", parts.Concat(active).Concat(live).Distinct())}\n{app.ErrorsText}");
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    private static async Task<List<(string State, int? CreatedBy)>> AutoJobsAsync(Stand s, int periodKey)
    {
        // ✎ P-1204-ISSUES-ONE-SOURCE: закритий місяць правки — задача аркуша правки (ціль `-auto-s{аркуш}`).
        var target = $"IRecalculationJob~{CalculationTrigger.AutoTargetOf(s.Document.DocumentId, new PeriodKey(periodKey))}";
        await using var db = s.Builder.CreateContext();
        var rows = await db.JobProgresses.AsNoTracking()
            .Where(p => p.JobId.StartsWith(target + "~") || p.JobId.StartsWith(target + "-s") || p.TargetKey == target
                        || p.TargetKey!.StartsWith(target + "-s"))
            .Select(p => new { p.State, p.CreatedByUserId })
            .ToListAsync().ConfigureAwait(false);
        return [.. rows.Select(r => (r.State, r.CreatedByUserId))];
    }

    private static async Task<HttpResponseMessage> PatchRawAsync(HttpClient client, Stand s, int rowIndex, decimal value)
    {
        var table = await JsonAsync(
            await client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/tables/{s.Document.TableInstanceId}", UriKind.Relative)).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        var key = s.RowKeys[rowIndex];
        var version = table.GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == key).GetProperty("rowVersion").GetString();

        return await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Document.TableInstanceId,
                periodKey = s.PeriodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = key,
                        baseVersion = version,
                        cells = new object[] { new { columnCode = s.ValueColumn, value = value.ToString(CultureInfo.InvariantCulture) } },
                    },
                },
            }).ConfigureAwait(false);
    }
}
