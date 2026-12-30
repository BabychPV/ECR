using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ D-603 крок 2: схема прив'язки комірки до PI (<c>ext.CellSourceBinding</c>, <c>ext.CellSourceValue</c>) і вид джерела
/// позначки ручного значення (<c>doc.CellFormulaOverride.SourceKind/BindingId</c>) — на справжньому SQL Server.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально): прибрати фільтр <c>[IsActive] = 1</c> з <c>UQ_CellSourceBinding_Cell</c> — червоніє
/// повторна прив'язка після зняття; прибрати <c>CK_CSB_Window</c> — червоніє відмова години 24; прибрати чистку
/// <c>CellSourceValues</c> з <c>DocumentDeletionStore</c> — червоніє тест видалення документа.
/// </remarks>
[Collection("SqlServer")]
public sealed class CellSourceBindingSchemaTests(SqlServerFixture sql)
{
    private static readonly DateTime At = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Прив_язка_з_власним_вікном_зберігається_і_читається_тим_самим_вікном()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 2);

        // «З 26-го попереднього місяця по 25-те включно»: кінець виключно — 26-те поточного.
        var window = CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0);
        int id;
        await using (var db = builder.CreateContext())
        {
            var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            id = (await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey, window)).Id;
        }

        await using var check = builder.CreateContext();
        var stored = await check.CellSourceBindings.AsNoTracking().SingleAsync(b => b.Id == id);

        Assert.Equal(window, stored.Window);
        Assert.Equal(CellWindowKind.Custom, stored.WindowKind);
        Assert.Equal((short)-1, stored.StartMonthOffset);
        Assert.Equal((short)26, stored.EndDay);
        Assert.Equal(AggregationKind.TimeWeightedAvg, stored.Aggregation);
        Assert.True(stored.AllowManualOverride);
        Assert.True(stored.IsActive);
        Assert.NotEmpty(stored.RowVersion);
        Assert.Equal(DateTimeKind.Utc, stored.CreatedAt.Kind);

        // Межі вікна з бази — ті самі, що в домені: січень колонки → 26.12 попереднього року … 26.01 (виключно).
        var (from, to) = stored.Window.LocalBounds(2027, 1);
        Assert.Equal(new DateTime(2026, 12, 26), from);
        Assert.Equal(new DateTime(2027, 1, 26), to);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Вікно_N_днів_до_кінця_місяця_зберігається_від_ємним_днем()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);

        // Початок — за 28 днів до кінця попереднього місяця (день −27), кінець — за 3 дні до кінця поточного (день −2).
        var window = CellWindowSpec.Custom(-1, -27, 0, 0, -2, 0);
        int id;
        await using (var db = builder.CreateContext())
        {
            var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            id = (await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey, window)).Id;
        }

        var row = await ScalarAsync<string>(
            $"SELECT CONCAT(StartDay, '|', EndDay, '|', TYPE_NAME(c.system_type_id)) FROM ext.CellSourceBinding "
            + $"CROSS JOIN sys.columns c WHERE Id = {id} AND c.object_id = OBJECT_ID(N'ext.CellSourceBinding') AND c.name = N'StartDay'");
        Assert.Equal("-27|-2|smallint", row);

        await using var check = builder.CreateContext();
        var stored = await check.CellSourceBindings.AsNoTracking().SingleAsync(b => b.Id == id);
        Assert.Equal(window, stored.Window);

        // Березень 2028: з 02.02 (29 − 27) до 29.03 (31 − 2, виключно).
        var (from, to) = stored.Window.LocalBounds(2028, 3);
        Assert.Equal(new DateTime(2028, 2, 2), from);
        Assert.Equal(new DateTime(2028, 3, 29), to);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Календарний_місяць_зберігається_розгорнутим_і_читається_як_CalendarMonth()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);

        int id;
        await using (var db = builder.CreateContext())
        {
            var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            id = (await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey)).Id;
        }

        var row = await ScalarAsync<string>(
            $"SELECT CONCAT(WindowKind, '|', StartMonthOffset, '|', StartDay, '|', StartHour, '|', EndMonthOffset, '|', EndDay, '|', EndHour) FROM ext.CellSourceBinding WHERE Id = {id}");
        Assert.Equal("0|0|1|0|1|1|0", row);

        await using var check = builder.CreateContext();
        Assert.Same(CellWindowSpec.CalendarMonth, (await check.CellSourceBindings.AsNoTracking().SingleAsync(b => b.Id == id)).Window);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Друга_чинна_прив_язка_тієї_самої_комірки_відмовляє_а_після_зняття_проходить()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);

        await using var db = builder.CreateContext();
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
        var first = await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey);

        var thrown = await Assert.ThrowsAsync<DbUpdateException>(
            () => CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey));
        var sqlError = Assert.IsType<SqlException>(thrown.InnerException);
        Assert.Equal(2601, sqlError.Number);
        Assert.Contains("UQ_CellSourceBinding_Cell", sqlError.Message, StringComparison.Ordinal);

        db.ChangeTracker.Clear();
        var tracked = await db.CellSourceBindings.SingleAsync(b => b.Id == first.Id);
        tracked.Deactivate(At);
        await db.SaveChangesAsync();

        // Знята прив'язка лишається (на неї посилаються значення й позначки), а комірку можна прив'язати наново.
        var second = await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, await db.CellSourceBindings.CountAsync(b => b.ColumnDefId == doc.ColumnDefIds[1] && b.RowKey == rowKey));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    [InlineData("StartHour = 24", "CK_CSB_Window")]
    [InlineData("EndDay = 32", "CK_CSB_Window")]
    [InlineData("StartDay = -28", "CK_CSB_Window")]
    [InlineData("EndDay = -28", "CK_CSB_Window")]
    [InlineData("StartMonthOffset = -13", "CK_CSB_Window")]
    [InlineData("EndMonthOffset = 13", "CK_CSB_Window")]
    [InlineData("Aggregation = 8", "CK_CSB_Kinds")]
    [InlineData("WindowKind = 2", "CK_CSB_Kinds")]
    public async Task Межі_вікна_й_переліки_тримає_база(string assignment, string constraint)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);

        int id;
        await using (var db = builder.CreateContext())
        {
            var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            id = (await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey)).Id;
        }

        var error = await Assert.ThrowsAsync<SqlException>(
            () => ExecuteAsync($"UPDATE ext.CellSourceBinding SET {assignment} WHERE Id = {id};"));
        Assert.Equal(547, error.Number);
        Assert.Contains(constraint, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Позначка_PI_зберігає_вид_і_прив_язку_а_формула_лишається_типовою()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 3, rowCount: 2);

        await using (var db = builder.CreateContext())
        {
            var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            var binding = await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey);

            db.CellFormulaOverrides.Add(CellFormulaOverride.ReplacingPi(
                new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[1]), doc.TableInstanceId, binding.Id,
                "Акт замірів", binding.CreatedByUserId, At));
            db.CellFormulaOverrides.Add(new CellFormulaOverride(
                new CellAddress(doc.PeriodKey, doc.RowIds[1], doc.ColumnDefIds[2]), doc.TableInstanceId,
                "Ручне замість формули", binding.CreatedByUserId, At));
            await db.SaveChangesAsync();
        }

        await using var check = builder.CreateContext();
        var marks = await check.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.PeriodKeyValue == doc.PeriodKey.Value && o.TableInstanceId == doc.TableInstanceId)
            .OrderBy(o => o.TableRowId)
            .ToListAsync();

        Assert.Equal(2, marks.Count);
        Assert.Equal(CellOverrideSourceKind.Pi, marks[0].SourceKind);
        Assert.NotNull(marks[0].BindingId);
        Assert.Equal(CellOverrideSourceKind.Formula, marks[1].SourceKind);
        Assert.Null(marks[1].BindingId);

        // Сирий INSERT без нових колонок (архів, інструменти) — DEFAULT 0 і NULL.
        await ExecuteAsync($"""
            INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId)
            VALUES ({doc.PeriodKey.Value}, {doc.RowIds[1]}, {doc.ColumnDefIds[1]}, {doc.TableInstanceId}, N'Сирий', '2026-12-18T09:00:00', 1);
            """);
        Assert.Equal("0|~", await ScalarAsync<string>(
            $"SELECT CONCAT(SourceKind, '|', ISNULL(CONVERT(nvarchar(12), BindingId), N'~')) FROM doc.CellFormulaOverride WHERE PeriodKey = {doc.PeriodKey.Value} AND TableRowId = {doc.RowIds[1]} AND ColumnDefId = {doc.ColumnDefIds[1]}"));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    [InlineData("1", "NULL", "CK_CellFormulaOverride_Source")]
    [InlineData("0", "@binding", "CK_CellFormulaOverride_Source")]
    [InlineData("1", "-1", "FK_CellFormulaOverride_Binding")]
    public async Task Позначка_з_невідповідним_видом_чи_чужою_прив_язкою_відмовляє(
        string sourceKind, string bindingId, string constraint)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);

        int binding;
        await using (var db = builder.CreateContext())
        {
            var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            binding = (await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey)).Id;
        }

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync($"""
            DECLARE @binding int = {binding};
            INSERT INTO doc.CellFormulaOverride
                (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId, SourceKind, BindingId)
            VALUES ({doc.PeriodKey.Value}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableInstanceId}, N'x',
                    '2026-12-18T09:00:00', 1, {sourceKind}, {bindingId});
            """));
        Assert.Equal(547, error.Number);
        Assert.Contains(constraint, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Значення_PI_зберігається_і_зникає_з_видаленням_документа_а_чуже_лишається()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);
        var other = await builder.BuildAsync(columnCount: 2, rowCount: 1);

        int bindingId;
        int otherBindingId;
        await using (var db = builder.CreateContext())
        {
            bindingId = (await CellSourceBindingTestKit.BindAsync(
                db, doc, doc.ColumnDefIds[1], await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0))).Id;
            otherBindingId = (await CellSourceBindingTestKit.BindAsync(
                db, other, other.ColumnDefIds[1], await CellSourceBindingTestKit.RowKeyAsync(db, other, 0))).Id;

            db.CellSourceValues.Add(new CellSourceValue(
                bindingId, doc.TableInstanceId, doc.PeriodKey.Value, 12.3456789012345678m, 99.5m, 744,
                new DateTime(2025, 12, 25, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 25, 19, 0, 0, DateTimeKind.Utc), At));
            db.CellSourceValues.Add(new CellSourceValue(
                otherBindingId, other.TableInstanceId, other.PeriodKey.Value, null, null, 0,
                new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 31, 19, 0, 0, DateTimeKind.Utc), At));
            await db.SaveChangesAsync();
        }

        await using (var db = builder.CreateContext())
        {
            var stored = await db.CellSourceValues.AsNoTracking()
                .SingleAsync(v => v.BindingId == bindingId && v.TableInstanceId == doc.TableInstanceId);
            Assert.Equal(12.3456789012345678m, stored.Value);
            Assert.Equal(99.5m, stored.PercentGood);
            Assert.Equal(744, stored.PointCount);
            Assert.Equal(DateTimeKind.Utc, stored.WindowStartUtc.Kind);

            await new DocumentDeletionStore(db).DeleteAsync(doc.DocumentId, CancellationToken.None);
        }

        await using var check = builder.CreateContext();
        Assert.False(await check.CellSourceValues.AnyAsync(v => v.TableInstanceId == doc.TableInstanceId));
        Assert.True(await check.CellSourceValues.AnyAsync(v => v.TableInstanceId == other.TableInstanceId));

        // Прив'язка — рівень шаблону: документ пішов, прив'язка лишилася.
        Assert.True(await check.CellSourceBindings.AnyAsync(b => b.Id == bindingId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Значення_з_порожнім_вікном_база_відмовляє()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);

        int bindingId;
        await using (var db = builder.CreateContext())
        {
            bindingId = (await CellSourceBindingTestKit.BindAsync(
                db, doc, doc.ColumnDefIds[1], await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0))).Id;
        }

        var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync($"""
            INSERT INTO ext.CellSourceValue
                (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt)
            VALUES ({bindingId}, {doc.TableInstanceId}, {doc.PeriodKey.Value}, 1, 50, 1,
                    '2026-01-01T00:00:00', '2026-01-01T00:00:00', '2026-01-02T00:00:00');
            """));
        Assert.Equal(547, error.Number);
        Assert.Contains("CK_CSV_Window", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// D-603: мапінг — якір прив'язки (FK Restrict). Видалення мапінгу з прив'язкою — 409 стану мапінгу з числом
    /// прив'язок, а не порушення FK (500); мапінг і прив'язка лишаються.
    /// </summary>
    /// <remarks>Мутація: без перевірки в <c>CollectionStore.RemoveFieldMapAsync</c> — <c>DbUpdateException</c> замість 409.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Видалення_мапінгу_з_прив_язкою_відмовляє_409_а_не_FK()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 2);
        int mapId;
        await using (var db = builder.CreateContext())
        {
            var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0);
            mapId = (await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], rowKey, CellWindowSpec.CalendarMonth)).EntityFieldMapId;
        }

        await using (var db = builder.CreateContext())
        {
            var map = await db.EntityFieldMaps.SingleAsync(m => m.Id == mapId);
            var store = new CollectionStore(db, new TestClock(At));

            var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(
                () => store.RemoveFieldMapAsync(map, CancellationToken.None));

            Assert.Equal(Ecr.Domain.Errors.ErrorCodes.EntityFieldMapStateConflict, refused.ErrorCode);
            Assert.Equal("err.ECR-INT-0409.mappingHasCellBindings", refused.Details!["messageKey"]);
            Assert.Equal(1, refused.Details["bindings"]);
        }

        await using var check = builder.CreateContext();
        Assert.True(await check.EntityFieldMaps.AnyAsync(m => m.Id == mapId));
    }

    /// <summary>
    /// A number from PI that was written while its document was being deleted does not keep the mapping of a switched-off binding. The number of a table
    /// that is there, or in the archive, does, and it stays.
    /// </summary>
    /// <remarks>MUTATIONS: drop the call - the first mapping is refused, red; drop the condition on <c>arc.TableInstance</c> - the archived number goes, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_number_without_its_table_does_not_keep_the_mapping()
    {
        var gone = await SwitchedOffBindingAsync(deleteDocument: true);
        var live = await SwitchedOffBindingAsync(deleteDocument: false);
        var archived = await SwitchedOffBindingAsync(deleteDocument: true);
        try
        {
            await ExecuteAsync(ToArchive(archived));

            Assert.Null(await RemoveMappingAsync(gone.MapId));
            foreach (var kept in new[] { live, archived })
            {
                Assert.IsType<Ecr.Application.Errors.BusinessRuleException>(await RemoveMappingAsync(kept.MapId));
                Assert.Equal(1, await NumbersAsync(kept.BindingId));
            }

            Assert.Equal(0, await NumbersAsync(gone.BindingId));
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM ext.EntityFieldMap WHERE Id = {gone.MapId}"));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM arc.TableInstance WHERE Id = {archived.InstanceId};");
        }
    }

    /// <summary>
    /// While a year goes to the archive or comes back a query can find its table in neither place. The mapping is refused then, and the number is
    /// there when the transfer has ended.
    /// </summary>
    /// <remarks>MUTATION: do not look at the result of <c>sp_getapplock</c> - the number of the moved year goes, red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task No_number_goes_while_a_year_is_being_moved(bool returned)
    {
        Assert.Equal(3, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM sys.sql_modules
            WHERE object_id IN (OBJECT_ID(N'arc.usp_ArchiveYear'), OBJECT_ID(N'arc.usp_RestoreYear'), OBJECT_ID(N'arc.usp_PurgeArchivedCalcResults'))
              AND definition LIKE N'%sp_getapplock @Resource = N''arc.transfer'', @LockMode = ''Exclusive'', @LockOwner = ''Session''%';
            """));
        var moving = await SwitchedOffBindingAsync(deleteDocument: true);
        var other = await SwitchedOffBindingAsync(deleteDocument: false);
        var arrives = returned
            ? ToArchive(moving with { DocumentId = other.DocumentId }).Replace("arc.", "doc.", StringComparison.Ordinal)
            : ToArchive(moving);
        try
        {
            await using (var archiving = new SqlConnection(sql.ConnectionString))
            {
                await archiving.OpenAsync();
                await using var transfer = archiving.CreateCommand();
                transfer.CommandText = "EXEC sp_getapplock @Resource = N'arc.transfer', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 15000;";
                await transfer.ExecuteNonQueryAsync();

                Assert.IsType<Ecr.Application.Errors.BusinessRuleException>(await RemoveMappingAsync(moving.MapId));
                Assert.Equal(1, await NumbersAsync(moving.BindingId));

                transfer.CommandText = arrives + " EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';";
                await transfer.ExecuteNonQueryAsync();
            }

            Assert.IsType<Ecr.Application.Errors.BusinessRuleException>(await RemoveMappingAsync(moving.MapId));
            Assert.Equal(1, await NumbersAsync(moving.BindingId));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM arc.TableInstance WHERE Id = {moving.InstanceId}; DELETE FROM doc.TableInstance WHERE Id = {moving.InstanceId};");
        }
    }

    /// <summary>The archive waits for nobody, so a press removes at most 2,000 numbers: with more the mapping is refused as before and all stay.</summary>
    /// <remarks>MUTATION: drop the limit - the numbers go and the mapping with them, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task More_numbers_without_a_table_than_one_press_removes_all_stay()
    {
        var many = await SwitchedOffBindingAsync(deleteDocument: true);
        await ExecuteAsync($"""
            INSERT INTO ext.CellSourceValue
                (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt)
            SELECT TOP (2000) {many.BindingId}, 8000000000000 + ROW_NUMBER() OVER (ORDER BY (SELECT 1)), {many.Period}, 1, 50, 1, '2026-01-01', '2026-02-01', '2026-02-01'
            FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            """);

        Assert.IsType<Ecr.Application.Errors.BusinessRuleException>(await RemoveMappingAsync(many.MapId));
        Assert.Equal(2001, await NumbersAsync(many.BindingId));

        await ExecuteAsync($"DELETE FROM ext.CellSourceValue WHERE BindingId = {many.BindingId} AND TableInstanceId = {many.InstanceId};");
        Assert.Null(await RemoveMappingAsync(many.MapId));
    }

    private sealed record SwitchedOff(int MapId, int BindingId, long InstanceId, int Period, long DocumentId, int TableDefId);

    /// <summary>A switched-off binding with one number from PI; the document of the number is deleted before the number is written.</summary>
    private async Task<SwitchedOff> SwitchedOffBindingAsync(bool deleteDocument)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();
        var binding = await CellSourceBindingTestKit.BindAsync(db, doc, doc.ColumnDefIds[1], await CellSourceBindingTestKit.RowKeyAsync(db, doc, 0));
        binding.Deactivate(At);
        await db.SaveChangesAsync();
        if (deleteDocument)
        {
            await new DocumentDeletionStore(db).DeleteAsync(doc.DocumentId, CancellationToken.None);
        }

        await ExecuteAsync($"""
            INSERT INTO ext.CellSourceValue
                (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt)
            VALUES ({binding.Id}, {doc.TableInstanceId}, {doc.PeriodKey.Value}, 1, 50, 1, '2026-01-01', '2026-02-01', '2026-02-01');
            """);
        return new SwitchedOff(binding.EntityFieldMapId, binding.Id, doc.TableInstanceId, doc.PeriodKey.Value, doc.DocumentId, doc.TableDefId);
    }

    private static string ToArchive(SwitchedOff of) => $"""
        INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
        VALUES ({of.Period}, {of.InstanceId}, {of.DocumentId}, {of.TableDefId}, '2026-01-01', '2026-01-01');
        """;

    private Task<int> NumbersAsync(int bindingId)
        => ScalarAsync<int>($"SELECT COUNT(*) FROM ext.CellSourceValue WHERE BindingId = {bindingId}");

    private async Task<Exception?> RemoveMappingAsync(int mapId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var map = await db.EntityFieldMaps.SingleAsync(m => m.Id == mapId);
        var refused = await Record.ExceptionAsync(() => new CollectionStore(db, new TestClock(At)).RemoveFieldMapAsync(map, CancellationToken.None));
        if (refused is null)
        {
            await transaction.CommitAsync();
        }

        return refused;
    }

    private async Task ExecuteAsync(string sqlText)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sqlText, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(query, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
