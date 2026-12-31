// tests/Ecr.Infrastructure.Tests/Persistence/SourceDeletionStoreTests.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Deletion;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// integ-source-delete-cascade (AC-U, AC-1, AC-2): з'єднання з транспортом SQL (не PI), сутність і потік, створені в тесті
/// штатними конструкторами, — перегляд наслідків рахує рядки за FK моделі (без кодів і імен таблиць у правилах), м'яке
/// видалення ховає й вимикає, відновлення повертає, стирання йде порціями <c>DELETE TOP (N)</c> і продовжується після обриву.
/// </summary>
/// <remarks>
/// ⚠ Свої коди на прогін — спільна тестова база не підмішує чужих. Мутації: (1) у плані стирання пропустити залежних
/// сутності — червоніє «порціями» (FK не дасть стерти сутність); (2) прибрати блок погодженого місяця в
/// <see cref="StreamImpactProvider"/> — червоніє «погоджений місяць блокує».
/// </remarks>
[Collection("SqlServer")]
public sealed partial class SourceDeletionStoreTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-U")]
    public async Task Перегляд_рахує_рядки_за_FK_моделі_а_видалення_ховає_вимикає_і_відновлюється()
    {
        var kit = await ArrangeAsync(points: 7, rows: 5);

        await using var db = Context();
        var store = new SourceDeletionStore(db);
        var scope = await store.ResolveScopeAsync(SourceDeletionKind.DataSource, kit.SourceId, default);
        Assert.NotNull(scope);
        Assert.Equal([kit.EntityId], scope!.EntityIds);
        Assert.Equal([kit.StreamId], scope.StreamIds);

        var impact = new SourceDeleteImpactBuilder(scope);
        foreach (var provider in Providers(db))
        {
            await provider.ContributeAsync(impact, default);
        }

        Assert.Equal(7, impact.Counts["ext.RawDataPoint"]);
        Assert.Equal(5, impact.Counts["calc.CalcSubjectSourceRow"]);
        Assert.Equal(5, impact.Counts["calc.CalculationResult"]);
        Assert.Equal(1, impact.Counts["ext.CollectionSchedule"]);
        Assert.Empty(impact.Blockers);
        Assert.Empty(impact.Running);
        var streams = Assert.Single(impact.Groups, g => g.Kind == SourceDeleteImpactKinds.Streams);
        Assert.Equal("ST_" + _tag, Assert.Single(streams.Items).Code);

        var deletionId = await SoftDeleteAsync(db, store, scope);

        await using (var check = Context())
        {
            var source = await check.DataSources.AsNoTracking().SingleAsync(s => s.Id == kit.SourceId);
            var entity = await check.SourceEntities.AsNoTracking().SingleAsync(e => e.Id == kit.EntityId);
            var stream = await check.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == kit.StreamId);
            Assert.NotNull(source.DeletedAt);
            Assert.False(source.IsActive);
            Assert.NotNull(entity.DeletedAt);
            Assert.False(entity.IsActive);
            Assert.NotNull(stream.DeletedAt);
            Assert.False(stream.IsActive);
            Assert.False((await check.CollectionSchedules.AsNoTracking().SingleAsync(s => s.SourceEntityId == kit.EntityId)).IsEnabled);
            Assert.Equal(7, await check.RawDataPoints.CountAsync(p => p.SourceEntityId == kit.EntityId)); // дані цілі до стирання
        }

        var live = await store.FindLiveAsync(SourceDeletionKind.DataSource, kit.SourceId, default);
        Assert.Equal(deletionId, live!.Id);
        Assert.True(live.CanRestore);

        SourceRestored? restored = null;
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            restored = await store.RestoreAsync(deletionId, 1, Now.AddDays(1), default);
            await tx.CommitAsync();
        }

        Assert.Equal([kit.EntityId], restored!.EntityIds);
        Assert.Equal([kit.StreamId], restored.StreamIds);
        await using (var check = Context())
        {
            Assert.True((await check.DataSources.AsNoTracking().SingleAsync(s => s.Id == kit.SourceId)).IsActive);
            Assert.Null((await check.SourceEntities.AsNoTracking().SingleAsync(e => e.Id == kit.EntityId)).DeletedAt);
            Assert.True((await check.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == kit.StreamId)).IsActive);
            Assert.True((await check.CollectionSchedules.AsNoTracking().SingleAsync(s => s.SourceEntityId == kit.EntityId)).IsEnabled);
            Assert.Equal(
                SourceDeletionState.Restored,
                (await check.SourceDeletions.AsNoTracking().SingleAsync(d => d.Id == deletionId)).State);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Стирання_порціями_DELETE_TOP_продовжується_після_обриву_і_прибирає_все()
    {
        var kit = await ArrangeAsync(points: 11, rows: 9);
        int deletionId;
        await using (var db = Context())
        {
            var store = new SourceDeletionStore(db);
            var scope = await store.ResolveScopeAsync(SourceDeletionKind.SourceEntity, kit.EntityId, default);
            deletionId = await SoftDeleteAsync(db, store, scope!, purgeAfter: Now);
            Assert.Contains(deletionId, await store.DueAsync(Now.AddSeconds(1), default));
        }

        // Три порції по 4 рядки, потім «обрив» (новий контекст) — і продовження до кінця.
        var steps = new List<SourcePurgeStep>();
        await using (var db = Context())
        {
            var store = new SourceDeletionStore(db);
            for (var i = 0; i < 3; i++)
            {
                steps.Add(await store.PurgeStepAsync(deletionId, 4, Now, NoBlock, default));
            }
        }

        Assert.All(steps, s => Assert.InRange(s.Deleted, 1, 4));
        Assert.All(steps, s => Assert.False(s.Done));

        await using (var db = Context())
        {
            var state = await db.SourceDeletions.AsNoTracking().SingleAsync(d => d.Id == deletionId);
            Assert.Equal(SourceDeletionState.Purging, state.State);
            Assert.Equal(steps.Sum(s => s.Deleted), state.RowsPurged);

            var store = new SourceDeletionStore(db);
            SourcePurgeStep step;
            var guard = 0;
            do
            {
                step = await store.PurgeStepAsync(deletionId, 4, Now, NoBlock, default);
                Assert.True(++guard < 200, "стирання не сходиться");
            }
            while (!step.Done);

            Assert.Equal([kit.StreamId], step.StreamIds);
        }

        await using (var check = Context())
        {
            Assert.False(await check.SourceEntities.AnyAsync(e => e.Id == kit.EntityId));
            Assert.False(await check.CalcSubjects.AnyAsync(s => s.Id == kit.StreamId));
            Assert.Equal(0, await check.RawDataPoints.CountAsync(p => p.SourceEntityId == kit.EntityId));
            Assert.Equal(0, await check.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == kit.StreamId));
            Assert.Equal(0, await check.CalculationResults.CountAsync(r => r.CalcSubjectId == kit.StreamId));
            Assert.True(await check.DataSources.AnyAsync(s => s.Id == kit.SourceId)); // з'єднання не видалялось — лише сутність
            var done = await check.SourceDeletions.AsNoTracking().SingleAsync(d => d.Id == deletionId);
            Assert.Equal(SourceDeletionState.Purged, done.State);
            Assert.True(done.RowsPurged >= 11 + 9 + 9);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-1")]
    public async Task Погоджений_місяць_потоку_блокує_з_переліком()
    {
        var kit = await ArrangeAsync(points: 1, rows: 1, approveMonth: true);

        await using var db = Context();
        var scope = await new SourceDeletionStore(db).ResolveScopeAsync(SourceDeletionKind.CalcSubject, kit.StreamId, default);
        var impact = new SourceDeleteImpactBuilder(scope!);
        foreach (var provider in Providers(db))
        {
            await provider.ContributeAsync(impact, default);
        }

        var blocker = Assert.Single(impact.Blockers);
        Assert.Equal(SourceDeleteKeys.Approved, blocker.Key);
        Assert.Contains(blocker.Items, i => i.Code == "ST_" + _tag && i.Detail!.Contains("202602", StringComparison.Ordinal));
    }

    /// <summary>
    /// F198: a calculation does not go away while another stream is its shadow - the shadow would lose the mark and get into the reports, one
    /// that is switched off too. A shadow that goes away together with it is no obstacle.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task A_calculation_with_a_shadow_is_not_deleted_before_it()
    {
        var kit = await ArrangeAsync(points: 1, rows: 1);
        var shadowId = await AddShadowAsync(kit);

        await using var db = Context();
        var blocker = Assert.Single(await BlockersAsync(db, SourceDeletionKind.CalcSubject, kit.StreamId));
        Assert.Equal("err.ECR-JOB-0409.sourceDeleteShadow", blocker.Key);
        Assert.Equal("SH_" + _tag, Assert.Single(blocker.Items).Code);

        Assert.Empty(await BlockersAsync(db, SourceDeletionKind.SourceEntity, kit.EntityId));
        Assert.Empty(await BlockersAsync(db, SourceDeletionKind.CalcSubject, shadowId));
    }

    /// <summary>
    /// F198: a shadow in the trash can still be restored, so the purge of its calculation waits for it; the mark is never taken off by the purge.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task The_purge_of_a_calculation_waits_for_its_shadow_in_the_trash()
    {
        var kit = await ArrangeAsync(points: 1, rows: 1);
        var shadowId = await AddShadowAsync(kit);
        await using (var db = Context())
        {
            await db.CalcSubjects.Where(s => s.Id == shadowId).ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, Now));
        }

        int deletionId;
        await using (var db = Context())
        {
            Assert.Empty(await BlockersAsync(db, SourceDeletionKind.CalcSubject, kit.StreamId));
            var store = new SourceDeletionStore(db);
            deletionId = await SoftDeleteAsync(db, store, (await store.ResolveScopeAsync(SourceDeletionKind.CalcSubject, kit.StreamId, default))!, Now);
        }

        await using (var db = Context())
        {
            var step = await new SourceDeletionStore(db).PurgeStepAsync(deletionId, 100, Now.AddMinutes(1), Guard(db), default);
            Assert.Equal("err.ECR-JOB-0409.sourceDeleteShadow", step.Blocked?.Key);
            Assert.Equal(0, step.Deleted);
            Assert.Equal(kit.StreamId, await db.CalcSubjects.AsNoTracking().Where(s => s.Id == shadowId).Select(s => s.ShadowOfId).SingleAsync());
        }

        // The mark is off: nothing would get into the reports by the purge any more.
        await using (var db = Context())
        {
            await db.CalcSubjects.Where(s => s.Id == shadowId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ShadowOfId, (int?)null));
            var store = new SourceDeletionStore(db);
            var steps = 0;
            while (!(await store.PurgeStepAsync(deletionId, 100, Now.AddHours(1), Guard(db), default)).Done)
            {
                Assert.True(++steps < 100, "the purge does not end");
            }

            Assert.False(await db.CalcSubjects.AnyAsync(s => s.Id == kit.StreamId));
            Assert.True(await db.CalcSubjects.AnyAsync(s => s.Id == shadowId));
        }
    }

    /// <summary>F198: the list of consequences is read again when the mark of the stream changed after it was shown.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task The_version_of_a_stream_changes_with_its_mark()
    {
        var kit = await ArrangeAsync(points: 1, rows: 1);
        var shadowId = await AddShadowAsync(kit);
        await using var db = Context();
        var store = new SourceDeletionStore(db);
        var marked = (await store.ResolveScopeAsync(SourceDeletionKind.CalcSubject, shadowId, default))!.Version;
        await db.CalcSubjects.Where(s => s.Id == shadowId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ShadowOfId, (int?)null));

        Assert.NotEqual(marked, (await store.ResolveScopeAsync(SourceDeletionKind.CalcSubject, shadowId, default))!.Version);
    }

    /// <summary>A shadow of the stream of the kit, of the same view, switched off.</summary>
    private async Task<int> AddShadowAsync(Kit kit)
    {
        await using var db = Context();
        var methodologyId = await db.CalcSubjects.AsNoTracking().Where(s => s.Id == kit.StreamId).Select(s => s.MethodologyId).SingleAsync();
        var shadow = new CalcSubject(
            "SH_" + _tag, "Shadow " + _tag, kit.SourceId, string.Empty, "EventId", "Start", methodologyId, CalcSubjectGrain.Event, null,
            new CalcSubjectStreamSettings(kit.EntityId, "EventId", null, null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null));
        shadow.SetShadowOf(kit.StreamId);
        db.CalcSubjects.Add(shadow);
        await db.SaveChangesAsync();
        await db.CalcSubjects.Where(s => s.Id == shadow.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false));
        return shadow.Id;
    }

    private async Task<IReadOnlyList<SourceDeleteBlocker>> BlockersAsync(EcrDbContext db, SourceDeletionKind kind, int id)
    {
        var impact = new SourceDeleteImpactBuilder((await new SourceDeletionStore(db).ResolveScopeAsync(kind, id, default))!);
        foreach (var provider in Providers(db))
        {
            await provider.ContributeAsync(impact, default);
        }

        return impact.Blockers;
    }

    /// <summary>The check of the purge task: only the providers that can refuse.</summary>
    private SourcePurgeGuard Guard(EcrDbContext db)
        => async (scope, ct) =>
        {
            var impact = new SourceDeleteImpactBuilder(scope);
            foreach (var provider in Providers(db).OfType<ISourceDeleteBlockerProvider>())
            {
                await provider.ContributeAsync(impact, ct);
            }

            return impact.Blockers.Count == 0 ? null : impact.Blockers[0];
        };

    private static async Task<int> SoftDeleteAsync(
        EcrDbContext db, SourceDeletionStore store, SourceDeletionScope scope, DateTime? purgeAfter = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var id = await store.SoftDeleteAsync(
            scope, new SourceSoftDelete(1, "test", new string('a', 64), "{}", Now, purgeAfter ?? Now.AddDays(30)), default);
        await tx.CommitAsync();
        return id;
    }

    private static Task<SourceDeleteBlocker?> NoBlock(SourceDeletionScope scope, CancellationToken ct)
        => Task.FromResult<SourceDeleteBlocker?>(null);

    private IReadOnlyList<ISourceDeleteImpactProvider> Providers(EcrDbContext db)
        => SourceDeleteImpactProviders.Create(db, new FixedClock(Now));

    private async Task<Kit> ArrangeAsync(int points, int rows, bool approveMonth = false)
    {
        await using var db = Context();
        var source = new DataSource(EcrCode.Create("SD_" + _tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + _tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, "VIEW_" + _tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        db.CollectionSchedules.Add(new CollectionSchedule(entity.Id, "0 0 * * * ?"));
        var run = new CollectionRun(entity.Id, Now.AddDays(-2), Now.AddDays(-1), false, null, Now.AddDays(-1));
        run.Complete("Succeeded", points, Now.AddDays(-1), null);
        db.CollectionRuns.Add(run);
        await db.SaveChangesAsync();
        for (var i = 0; i < points; i++)
        {
            var point = new RawDataPoint(entity.Id, "p" + i, Now.AddHours(-i), run.Id, Now);
            point.SetValue(i, null, null, "Good");
            db.RawDataPoints.Add(point);
        }

        var methodology = new Methodology(EcrCode.Create("SDM_" + _tag), Name("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var stream = new CalcSubject(
            "ST_" + _tag, "Stream " + _tag, source.Id, string.Empty, "EventId", "Start", methodology.Id, CalcSubjectGrain.Event, null,
            new CalcSubjectStreamSettings(entity.Id, "EventId", null, null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null));
        db.CalcSubjects.Add(stream);
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var calcRun = CalculationRun.ForSubject(stream.Id, 202602, null, Now);
        db.CalculationRuns.Add(calcRun);
        await db.SaveChangesAsync();
        calcRun.Complete("Succeeded", Now, null, null);
        calcRun.MakeCurrent();
        for (var i = 0; i < rows; i++)
        {
            var key = "r" + i;
            var row = new CalcSubjectSourceRow(stream.Id, key);
            var json = CalcSubjectValues.ToJson([new("EventId", key)]);
            row.Set(key, Now, 202602, Now, null, json, CalcSubjectValues.Hash(json), Now);
            db.CalcSubjectSourceRows.Add(row);
            db.CalculationResults.Add(await WithIdAsync(
                db, CalculationResult.ForSubject(calcRun.Id, stream.Id, version.Id, 202602, key, "Y", i, unitId)));
        }

        await db.SaveChangesAsync();

        if (approveMonth)
        {
            var period = new CalcSubjectPeriod(stream.Id, 202602);
            period.RecordRun(calcRun.Id, rows, rows, null, Now);
            period.Approve(1, Now);
            db.CalcSubjectPeriods.Add(period);
            await db.SaveChangesAsync();
        }

        return new Kit(source.Id, entity.Id, stream.Id);
    }

    private static async Task<CalculationResult> WithIdAsync(EcrDbContext db, CalculationResult result)
    {
        var id = (await db.Database.SqlQuery<long>($"SELECT NEXT VALUE FOR calc.CalculationResultSeq AS Value").ToListAsync()).Single();
        typeof(CalculationResult).GetProperty(nameof(CalculationResult.Id))!.SetValue(result, id);
        return result;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Kit(int SourceId, int EntityId, int StreamId);

    private sealed class FixedClock(DateTime now) : Domain.Abstractions.IClock
    {
        public DateTime UtcNow { get; } = now;
    }
}
