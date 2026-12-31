// tests/Ecr.Infrastructure.Tests/Persistence/SourceDeletionBlockAtPurgeTests.cs
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Deletion;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// L-рев'ю #1300 (integ-source-delete-cascade, раунд 2). MED-3: документи переліку = документи, рядки яких прибере стирання
/// (значення вікна рядків сутності без поточної мапи — теж). HIGH-1: погодження, що прийшло ПІСЛЯ видалення (за утримання),
/// зупиняє стирання (стан <see cref="SourceDeletionState.PurgeBlocked"/> з причиною), рядки-походження погодженого цілі;
/// зник блок — стирання йде далі, рядки сусідньої сутності того ж з'єднання цілі.
/// </summary>
/// <remarks>
/// Мутації (AC-R): (1) у <see cref="SourceDeletionStore"/> не кликати перевірку блоків перед порцією — червоніє
/// <c>Погодження_за_утримання_зупиняє_стирання_*</c>; (2) у <see cref="SourceDeletionDocuments"/> прибрати документи з рядків
/// плану — червоніє <c>Перелік_документів_дорівнює_набору_стирання_*</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class SourceDeletionBlockAtPurgeTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime At = new(2026, 2, 3, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-1")]
    public async Task Перелік_документів_дорівнює_набору_стирання_включно_з_рядками_без_поточної_мапи()
    {
        var kit = await ArrangeAsync();

        await using var db = kit.Builder.CreateContext();
        var scope = (await new SourceDeletionStore(db).ResolveScopeAsync(SourceDeletionKind.SourceEntity, kit.EntityId, default))!;

        var touches = await SourceDeletionDocuments.TouchesAsync(db, scope, default);
        var purged = await db.RowWindowValues.AsNoTracking().Where(v => v.SourceEntityId == kit.EntityId)
            .Join(db.TableInstances.AsNoTracking(), v => v.TableInstanceId, t => t.Id, (v, t) => t.DocumentId)
            .Distinct().ToListAsync();
        Assert.Equal(purged.Order(), touches.Select(t => t.DocumentId).Distinct().Order());
        Assert.Contains(touches, t => t.DocumentId == kit.Doc.DocumentId && t.SheetDefId == kit.Doc.SheetDefId
                                      && t.PeriodKey == kit.Doc.PeriodKey.Value);
        Assert.DoesNotContain(touches, t => t.DocumentId == kit.SiblingDoc.DocumentId);

        var impact = new SourceDeleteImpactBuilder(scope);
        foreach (var provider in SourceDeleteImpactProviders.Create(db, new FixedClock(Now)))
        {
            await provider.ContributeAsync(impact, default);
        }

        var documents = Assert.Single(impact.Groups, g => g.Kind == SourceDeleteImpactKinds.Documents);
        Assert.Contains(documents.Items, i => i.Code == kit.DocKey);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-2")]
    public async Task Погодження_за_утримання_зупиняє_стирання_а_зниклий_блок_відпускає_і_сусід_цілий()
    {
        var kit = await ArrangeAsync();
        int deletionId;
        await using (var db = kit.Builder.CreateContext())
        {
            var store = new SourceDeletionStore(db);
            var scope = (await store.ResolveScopeAsync(SourceDeletionKind.SourceEntity, kit.EntityId, default))!;
            await using var tx = await db.Database.BeginTransactionAsync();
            deletionId = await store.SoftDeleteAsync(
                scope, new SourceSoftDelete(1, "test", new string('a', 64), "{}", Now, Now), default);
            await tx.CommitAsync();
        }

        // День 10: документ погодили — рядки E стали походженням погодженого.
        await using (var db = kit.Builder.CreateContext())
        {
            var state = new ApprovalState(kit.Doc.DocumentId, kit.Doc.SheetDefId, kit.Doc.PeriodKey.Value);
            state.Submit(1, Now.AddDays(-1));
            state.Approve(1, Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        await using (var db = kit.Builder.CreateContext())
        {
            var store = new SourceDeletionStore(db);
            var first = await store.PurgeStepAsync(deletionId, 100, Now.AddMinutes(1), Guard(db), default);
            Assert.Equal(SourceDeleteKeys.Approved, first.Blocked?.Key);
            Assert.True(first.BlockedNow);
            Assert.Equal(0, first.Deleted);

            // Наступний щогодинний прохід — той самий блок, без нової події.
            var again = await store.PurgeStepAsync(deletionId, 100, Now.AddHours(1), Guard(db), default);
            Assert.NotNull(again.Blocked);
            Assert.False(again.BlockedNow);
        }

        await using (var db = kit.Builder.CreateContext())
        {
            var row = await db.SourceDeletions.AsNoTracking().SingleAsync(d => d.Id == deletionId);
            Assert.Equal(SourceDeletionState.PurgeBlocked, row.State);
            Assert.Contains(SourceDeleteKeys.Approved, row.BlockedJson!, StringComparison.Ordinal);
            Assert.True(await db.RowWindowValues.AnyAsync(v => v.SourceEntityId == kit.EntityId));
            Assert.True(await db.SourceEntities.AnyAsync(e => e.Id == kit.EntityId));
            Assert.Contains(deletionId, await new SourceDeletionStore(db).DueAsync(Now, default));

            var view = await new SourceDeletionStore(db).FindLiveAsync(SourceDeletionKind.SourceEntity, kit.EntityId, default);
            Assert.Equal(SourceDeleteKeys.Approved, view!.Blocked?.Key);
            Assert.True(view.CanRestore); // стирання ще не почалось — відновити можна
        }

        // Погодження зняли — стирання йде до кінця, сусідня сутність того ж з'єднання ціла.
        await using (var db = kit.Builder.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == kit.Doc.DocumentId).ExecuteDeleteAsync();
            var store = new SourceDeletionStore(db);
            SourcePurgeStep step;
            var guard = 0;
            var finished = 0;
            do
            {
                step = await store.PurgeStepAsync(deletionId, 100, Now.AddHours(2), Guard(db), default);
                finished += step.Finished ? 1 : 0;
                Assert.True(++guard < 100, "стирання не сходиться");
            }
            while (!step.Done);

            // Друге стирання того самого запису — без другого «завершено» (одна подія журналу).
            var twice = await store.PurgeStepAsync(deletionId, 100, Now.AddHours(3), Guard(db), default);
            Assert.True(twice.Done);
            Assert.False(twice.Finished);
            Assert.Equal(1, finished);
        }

        await using var check = kit.Builder.CreateContext();
        Assert.False(await check.SourceEntities.AnyAsync(e => e.Id == kit.EntityId));
        Assert.False(await check.RowWindowValues.AnyAsync(v => v.SourceEntityId == kit.EntityId));
        Assert.True(await check.SourceEntities.AnyAsync(e => e.Id == kit.SiblingId));
        Assert.True(await check.RowWindowValues.AnyAsync(v => v.SourceEntityId == kit.SiblingId));
        Assert.Equal(SourceDeletionState.Purged, (await check.SourceDeletions.AsNoTracking().SingleAsync(d => d.Id == deletionId)).State);
    }

    /// <summary>Та сама перевірка, що в задачі стирання: лише збирачі блоків.</summary>
    private static SourcePurgeGuard Guard(EcrDbContext db)
        => async (scope, ct) =>
        {
            var builder = new SourceDeleteImpactBuilder(scope);
            foreach (var provider in SourceDeleteImpactProviders.Create(db, new FixedClock(Now)).OfType<ISourceDeleteBlockerProvider>())
            {
                await provider.ContributeAsync(builder, ct);
            }

            return builder.Blockers.Count == 0 ? null : builder.Blockers[0];
        };

    private async Task<Kit> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);
        var siblingDoc = await builder.BuildAsync(columnCount: 2, rowCount: 1);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = builder.CreateContext();
        var source = new DataSource(EcrCode.Create("SDB_" + tag), Name("src"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, "E_" + tag, RegistrySourceKind.External);
        var sibling = new SourceEntity(source.Id, "F_" + tag, RegistrySourceKind.External);
        db.SourceEntities.AddRange(entity, sibling);
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        // Значення вікна рядків без RowWindowSource: мапу «перепривʼязали», а рядки старої лишились — поточні мапи їх не бачать.
        await AddWindowValueAsync(db, doc, entity.Id, tag + "A", unitId);
        await AddWindowValueAsync(db, siblingDoc, sibling.Id, tag + "B", unitId);
        var key = await db.Documents.AsNoTracking().Where(d => d.Id == doc.DocumentId).Select(d => d.BusinessKey).SingleAsync();
        return new Kit(builder, doc, siblingDoc, key, entity.Id, sibling.Id);
    }

    private static async Task AddWindowValueAsync(EcrDbContext db, TestDocument doc, int entityId, string tag, int unitId)
    {
        var start = new ColumnDef(doc.TableDefId, EcrCode.Create($"START_{tag}"), Name("Start"), 10, CellDataType.Date);
        var end = new ColumnDef(doc.TableDefId, EcrCode.Create($"END_{tag}"), Name("End"), 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync();
        var target = await db.ColumnDefs.SingleAsync(c => c.Id == doc.ColumnDefIds[1]);
        var map = RowWindowMap.Create(target, start, end, null, RowWindowSummaryKind.Total, isStep: true, unitId);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();
        var rowKey = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.Id == doc.RowIds[0])
            .Select(r => r.RowKeyValue).SingleAsync();
        db.RowWindowValues.Add(new RowWindowValue(
            doc.PeriodKey.Value, doc.TableInstanceId, rowKey, target.Id, map.Id, entityId, "Any|Flow",
            At, At.AddSeconds(900), RowWindowSummaryKind.Total, unitId, At.AddHours(1)));
        await db.SaveChangesAsync();
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Kit(TestDocumentBuilder Builder, TestDocument Doc, TestDocument SiblingDoc, string DocKey, int EntityId, int SiblingId);

    private sealed class FixedClock(DateTime now) : Domain.Abstractions.IClock
    {
        public DateTime UtcNow { get; } = now;
    }
}
