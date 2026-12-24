// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthWorld.cs
using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 L0: спільний світ тестів «з місяця» (<see cref="FromMonthWorld"/>) для файлів-частин ланок L1–L4
/// (<c>…FromMonthSheetStates.cs</c>, <c>…FromMonthHeader.cs</c> тощо) — щоб кожна ланка не будувала світ заново.
/// </summary>
/// <remarks>
/// Типовий світ (план B2 §3): документ із місяцями 209901–209904 (2099 — сторож B101: стан періоду на справжньому годиннику) (у кожному — екземпляр таблиці зі значеннями), шаблон v1 → v2
/// (<see cref="Target"/>), перенос «з 209903» застосовано справжнім HTTP з увімкненим ключем
/// <c>Documents:VersionMigration:FromMonthEnabled</c> (лише в межах світу; типове значення ключа лишається <c>false</c>).
/// Періоди &lt; X — на аркуші/таблиці/колонках v1, ≥ X — на v2 (<see cref="FromMonthWorld.SheetOf"/>,
/// <see cref="FromMonthWorld.VersionOf"/>).
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>Параметри світу «з місяця».</summary>
    private sealed record FromMonthOptions
    {
        /// <summary>Чим v2 відрізняється від v1 (типово — лише нова колонка C4).</summary>
        public Target Target { get; init; } = Target.AddsC4Only;

        /// <summary>Періоди документа за зростанням; перший — період будівника, решта — з екземпляром і значеннями.</summary>
        public IReadOnlyList<int> Periods { get; init; } = [209901, 209902, 209903, 209904];

        /// <summary>X — перший період на новій версії.</summary>
        public int FromPeriodKey { get; init; } = 209903;

        /// <summary>Друге право ролі користувача світу (поруч із правом переносу).</summary>
        public string? ExtraPermission { get; init; } = "Document.View";

        /// <summary>Періоди, у яких основний аркуш затверджено ДО переносу (стан на аркуші v1).</summary>
        public IReadOnlyList<int> ApprovedPeriods { get; init; } = [];

        /// <summary>Періоди, які відкрити для правки (проєкт тоді активується).</summary>
        public IReadOnlyList<int> OpenPeriods { get; init; } = [];

        /// <summary>У v1 є ще аркуш, якого немає у v2 (входить до складу документа) — <see cref="FromMonthWorld.DroppedSheetDefId"/>.</summary>
        public bool SheetDroppedInTarget { get; init; }

        /// <summary>У v2 є ще аркуш, якого немає у v1 — <see cref="FromMonthWorld.AddedSheetDefId"/>.</summary>
        public bool SheetAddedInTarget { get; init; }

        /// <summary>Підготовка даних ланки ДО переносу (застосунок і клієнт уже є).</summary>
        public Func<FromMonthWorld, Task>? BeforeMigrateAsync { get; init; }

        /// <summary><c>false</c> — світ без переносу (для «до/після» в самому тесті: <see cref="MigrateFromMonthAsync"/>).</summary>
        public bool Migrate { get; init; } = true;
    }

    /// <summary>Світ «з місяця»: сценарій переносу, екземпляри за періодами, застосунок і клієнт користувача світу.</summary>
    private sealed class FromMonthWorld(
        Scenario scenario,
        IReadOnlyDictionary<int, TestPeriodInstance> instances,
        int fromPeriodKey,
        int? droppedSheetDefId,
        int? addedSheetDefId,
        IDisposable flag,
        EcrApiFactory app,
        HttpClient client) : IDisposable
    {
        /// <summary>Сценарій переносу (документ будівника, цільова версія, її аркуш/таблиця/колонки, користувач).</summary>
        public Scenario S { get; } = scenario;

        /// <summary>Екземпляр таблиці за кожним періодом (перший — екземпляр будівника).</summary>
        public IReadOnlyDictionary<int, TestPeriodInstance> Instances { get; } = instances;

        /// <summary>X.</summary>
        public int FromPeriodKey { get; } = fromPeriodKey;

        /// <summary>Аркуш v1 без відповідника у v2 (<see cref="FromMonthOptions.SheetDroppedInTarget"/>).</summary>
        public int? DroppedSheetDefId { get; } = droppedSheetDefId;

        /// <summary>Аркуш v2 без відповідника у v1 (<see cref="FromMonthOptions.SheetAddedInTarget"/>).</summary>
        public int? AddedSheetDefId { get; } = addedSheetDefId;

        /// <summary>Застосунок з увімкненим ключем «з місяця».</summary>
        public EcrApiFactory App { get; } = app;

        /// <summary>Клієнт користувача світу (право переносу + <see cref="FromMonthOptions.ExtraPermission"/>, грант Manage).</summary>
        public HttpClient Client { get; } = client;

        /// <summary>Документ.</summary>
        public long DocumentId => S.Doc.DocumentId;

        /// <summary>Проєкт.</summary>
        public int ProjectId => S.Doc.ProjectId;

        /// <summary>v1.</summary>
        public int SourceVersionId => S.Doc.TemplateVersionId;

        /// <summary>v2.</summary>
        public int TargetVersionId => S.TargetVersionId;

        /// <summary>Версія, на якій живе період після переносу.</summary>
        public int VersionOf(int periodKey) => periodKey < FromPeriodKey ? SourceVersionId : TargetVersionId;

        /// <summary>Основний аркуш, під яким живуть стани періоду після переносу.</summary>
        public int SheetOf(int periodKey) => periodKey < FromPeriodKey ? S.Doc.SheetDefId : S.TargetSheetDefId;

        /// <summary>Таблиця, на якій живе екземпляр періоду після переносу.</summary>
        public int TableOf(int periodKey) => periodKey < FromPeriodKey ? S.Doc.TableDefId : S.TargetTableDefId;

        /// <inheritdoc />
        public void Dispose()
        {
            Client.Dispose();
            App.Dispose();
            flag.Dispose();
        }
    }

    /// <summary>Будує світ «з місяця» і (типово) застосовує перенос «з X». Світ звільняти (<c>using var w = …</c>).</summary>
    private async Task<FromMonthWorld> ArrangeFromMonthAsync(FromMonthOptions? options = null)
    {
        options ??= new FromMonthOptions();
        Assert.Contains(options.FromPeriodKey, options.Periods);

        var s = await ArrangeAsync(options.Target, extraPermission: options.ExtraPermission, periodKey: options.Periods[0])
            .ConfigureAwait(false);
        var added = await AddMonthsAsync(s, [.. options.Periods.Skip(1)]).ConfigureAwait(false);
        var instances = new Dictionary<int, TestPeriodInstance>
        {
            [s.Doc.PeriodKey.Value] = new(s.Doc.PeriodKey, s.Doc.TableInstanceId, s.Doc.RowIds, []),
        };
        foreach (var instance in added)
        {
            instances[instance.PeriodKey.Value] = instance;
        }

        int? dropped = null;
        int? addedSheet = null;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            if (options.SheetDroppedInTarget)
            {
                var sheet = new SheetDef(s.Doc.TemplateVersionId, EcrCode.Create("DROP" + s.Tag), Name("Dropped " + s.Tag), 2);
                db.SheetDefs.Add(sheet);
                await db.SaveChangesAsync().ConfigureAwait(false);
                var document = await db.Documents.Include(d => d.Sheets).SingleAsync(d => d.Id == s.Doc.DocumentId).ConfigureAwait(false);
                document.IncludeSheet(sheet.Id);
                dropped = sheet.Id;
            }

            if (options.SheetAddedInTarget)
            {
                var sheet = new SheetDef(s.TargetVersionId, EcrCode.Create("ADD" + s.Tag), Name("Added " + s.Tag), 2);
                db.SheetDefs.Add(sheet);
                await db.SaveChangesAsync().ConfigureAwait(false);
                addedSheet = sheet.Id;
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        foreach (var period in options.ApprovedPeriods)
        {
            await SetSheetStateAsync(s.Doc.DocumentId, s.Doc.SheetDefId, period, DocumentStatus.Approved).ConfigureAwait(false);
        }

        if (options.OpenPeriods.Count > 0)
        {
            await OpenPeriodsAsync(s, options.OpenPeriods).ConfigureAwait(false);
        }

        var flag = FromMonthOn();
        var app = new EcrApiFactory(sql);
        HttpClient? client = null;
        try
        {
            client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
            var world = new FromMonthWorld(s, instances, options.FromPeriodKey, dropped, addedSheet, flag, app, client);
            if (options.BeforeMigrateAsync is not null)
            {
                await options.BeforeMigrateAsync(world).ConfigureAwait(false);

                // Старт застосунку прогріває знімок чинної версії (MetadataWarmup), а підготовка ланки могла додати до v1/v2
                // структуру прямо в базу (поля шапки, прив'язки) без зміни ревізії — без скидання план переносу, «Перевірити»
                // й подання читали б знімок v1 без неї.
                await using var scope = app.Services.CreateAsyncScope();
                var metadata = scope.ServiceProvider.GetRequiredService<IMetadataCache>();
                await metadata.InvalidateAsync(s.Doc.TemplateVersionId, CancellationToken.None).ConfigureAwait(false);
                await metadata.InvalidateAsync(s.TargetVersionId, CancellationToken.None).ConfigureAwait(false);
            }

            if (options.Migrate)
            {
                await MigrateFromMonthAsync(world).ConfigureAwait(false);
            }

            return world;
        }
        catch
        {
            client?.Dispose();
            app.Dispose();
            flag.Dispose();
            throw;
        }
    }

    /// <summary>Застосовує перенос «з X» світу (Safe; перейменування таблиці — якщо його робить <see cref="Target"/>).</summary>
    private static async Task MigrateFromMonthAsync(FromMonthWorld w)
    {
        var renames = w.S.TargetTableCode != w.S.SourceTableCode ? Renames(w.S) : null;
        using var response = await PostRangeAsync(w.Client, w.S, dryRun: false, "FromMonth", w.FromPeriodKey, renames: renames)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"перенос з {w.FromPeriodKey}: {response.StatusCode}: {body} {w.App.ErrorsText}");
        Assert.True(JsonDocument.Parse(body).RootElement.GetProperty("applied").GetBoolean(), body);
        await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(false);   // кеш маркерів міграції оновлюється раз на 2 с
    }

    /// <summary>Стан аркуша документа за період (з подією в журналі) — напр. «затверджено до переносу».</summary>
    private async Task SetSheetStateAsync(long documentId, int sheetDefId, int periodKey, DocumentStatus status)
    {
        Assert.True(status is DocumentStatus.Submitted or DocumentStatus.Approved, $"стан {status} світ не ставить");
        var now = DateTime.UtcNow;
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var state = new ApprovalState(documentId, sheetDefId, periodKey);
        state.Submit(1, now);
        db.ApprovalEvents.Add(new ApprovalEvent(
            documentId, sheetDefId, periodKey, DocumentStatus.Draft, DocumentStatus.Submitted, ApprovalAction.Submit, 1, now));
        if (status == DocumentStatus.Approved)
        {
            state.Approve(1, now.AddMinutes(1));
            db.ApprovalEvents.Add(new ApprovalEvent(
                documentId, sheetDefId, periodKey, DocumentStatus.Submitted, DocumentStatus.Approved, ApprovalAction.Approve, 1,
                now.AddMinutes(1)));
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Стан аркуша за період (<c>null</c> — рядка стану немає).</summary>
    private async Task<DocumentStatus?> SheetStateAsync(long documentId, int sheetDefId, int periodKey)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == documentId && a.SheetDefId == sheetDefId && a.PeriodKey == periodKey && a.SheetCopyId == null)
            .Select(a => (DocumentStatus?)a.Status)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);
    }

    /// <summary>Активує проєкт і відкриває періоди для правки.</summary>
    private async Task OpenPeriodsAsync(Scenario s, IReadOnlyCollection<int> periods)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var now = DateTime.UtcNow;
        var project = await db.Projects.FirstAsync(p => p.Id == s.Doc.ProjectId).ConfigureAwait(false);
        if (project.Status == ProjectStatus.Draft)
        {
            project.Activate(now);
        }

        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        foreach (var key in periods)
        {
            var period = await db.Periods.FirstAsync(p => p.ProjectId == s.Doc.ProjectId && p.PeriodKeyValue == key).ConfigureAwait(false);
            period.RecomputeBoundaries(policy, AtyrauZone);
            period.AdvanceTo(PeriodState.Open, now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Самоперевірка світу (щоб ланки L1–L4 спирались на перевірене): шкала v1/v2 з X, версія кожного періоду (SQL і служба
    /// шкали з шаблоном), затверджене до X лишилось на аркуші v1, екземпляри періодів — на таблиці своєї версії, склад — на v2
    /// (крім аркуша, якого у v2 немає, — він лишається на старому Id).
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Світ_з_місяця_будується_і_кожен_період_живе_на_своїй_версії()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            ApprovedPeriods = [209902],
            SheetDroppedInTarget = true,
            SheetAddedInTarget = true,
        }).ConfigureAwait(true);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var line = await db.ProjectTemplateVersions.AsNoTracking()
            .Where(t => t.ProjectId == w.ProjectId).OrderBy(t => t.FromPeriodKey)
            .Select(t => new { t.FromPeriodKey, t.TemplateVersionId }).ToListAsync().ConfigureAwait(true);
        Assert.Equal([(209901, w.SourceVersionId), (209903, w.TargetVersionId)], line.Select(t => (t.FromPeriodKey, t.TemplateVersionId)));

        var timeline = new ProjectVersionTimelineService(new Microsoft.Extensions.Caching.Memory.MemoryCache(
            new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()), db);
        foreach (var period in w.Instances.Keys)
        {
            var viaSql = await db.Documents.AsNoTracking().Where(d => d.Id == w.DocumentId)
                .Select(d => EcrDbContext.VersionOf(d.ProjectId, period)).SingleAsync().ConfigureAwait(true);
            Assert.Equal(w.VersionOf(period), viaSql);
            Assert.Equal(w.VersionOf(period), await timeline.VersionOfFreshAsync(w.ProjectId, null, period, CancellationToken.None).ConfigureAwait(true));

            var instance = await db.TableInstances.AsNoTracking()
                .SingleAsync(t => t.PeriodKeyValue == period && t.Id == w.Instances[period].TableInstanceId).ConfigureAwait(true);
            Assert.Equal(w.TableOf(period), instance.TableDefId);
        }

        Assert.Equal(DocumentStatus.Approved, await SheetStateAsync(w.DocumentId, w.SheetOf(209902), 209902).ConfigureAwait(true));
        Assert.Equal(w.S.Doc.SheetDefId, w.SheetOf(209902));

        // Склад: основний аркуш - на v2; аркуш, якого у v2 немає, - на старому Id.
        var composition = await db.DocumentSheets.AsNoTracking()
            .Where(x => x.DocumentId == w.DocumentId).Select(x => x.SheetDefId).ToListAsync().ConfigureAwait(true);
        Assert.Contains(w.S.TargetSheetDefId, composition);
        Assert.Contains(w.DroppedSheetDefId!.Value, composition);
        Assert.DoesNotContain(w.S.Doc.SheetDefId, composition);
    }
}
