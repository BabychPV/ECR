using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Q-17 (LAND-YEAR L6, G1/G2/G4): спільна підготовка читачів таблиці «місяці в колонках» — документ з календарем
/// 2026-01…12 (усі Open), екземпляри жовтня (перегляд), січня (якір року) і листопада; запис — справжнім
/// <see cref="PatchCellsHandler"/> з роутером і <c>MonthRoutedCellStore</c> (як <c>CellHistoryMonthRoutedTests</c>).
/// </summary>
/// <remarks>
/// Колонки: 0 — рядкова, 1 — звичайна (<c>PLAIN</c>, власник — якір 202601), 2.. — M1..M12 (власник M{m} — період m).
/// <see cref="Routing"/> = <c>false</c> — прапор <c>Collection:MonthColumnRouting</c> вимкнено (контроль: запис і читання
/// фізичні, як до Q-17). Межі читання — справжня <see cref="AccessDecisionService"/>; підмінено лише побудову профілю.
/// </remarks>
internal sealed class MonthRoutedReadWorld : IDisposable
{
    public const int Oct = 202610;
    public const int Jan = 202601;
    public const int Nov = 202611;

    public static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _connectionString;
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    private MonthRoutedReadWorld(
        string connectionString, bool routing, TestDocument doc, string rowKey, IReadOnlyDictionary<int, string> codes,
        IReadOnlyDictionary<int, long> instances)
    {
        _connectionString = connectionString;
        Routing = routing;
        Doc = doc;
        RowKey = rowKey;
        Codes = codes;
        Instances = instances;
    }

    /// <summary>Прапор маршрутизації.</summary>
    public bool Routing { get; }

    /// <summary>Документ (екземпляр <see cref="TestDocument.TableInstanceId"/> — жовтень).</summary>
    public TestDocument Doc { get; }

    /// <summary>Ключ єдиного рядка.</summary>
    public string RowKey { get; }

    /// <summary>Коди колонок за індексом.</summary>
    public IReadOnlyDictionary<int, string> Codes { get; }

    /// <summary>Екземпляри таблиці за періодом (жовтень, січень, листопад).</summary>
    public IReadOnlyDictionary<int, long> Instances { get; }

    /// <summary>Звичайна (не-місячна) колонка.</summary>
    public int Plain => Doc.ColumnDefIds[1];

    /// <summary>Місячна колонка M{m}.</summary>
    public int Month(int m) => Doc.MonthColumnDefIds[m - 1];

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();

    /// <summary>Будує документ.</summary>
    public static async Task<MonthRoutedReadWorld> ArrangeAsync(string connectionString, bool routing = true)
    {
        var builder = new TestDocumentBuilder(connectionString);
        var doc = await builder.BuildAsync(
            Oct, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12,
            ct: CancellationToken.None);

        await using (var db = builder.CreateContext())
        {
            for (var m = 1; m <= 12; m++)
            {
                var key = (2026 * 100) + m;
                var period = key == Oct
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Oct)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            await db.SaveChangesAsync();
        }

        var jan = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Jan));
        var nov = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov));

        await using var read = builder.CreateContext();
        var columns = await read.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId).ToDictionaryAsync(c => c.Id);
        var rowKey = await read.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();

        var codes = new Dictionary<int, string>();
        for (var i = 0; i < doc.ColumnDefIds.Count; i++)
        {
            codes[i] = columns[doc.ColumnDefIds[i]].Code;
        }

        return new MonthRoutedReadWorld(
            connectionString, routing, doc, rowKey, codes,
            new Dictionary<int, long> { [Oct] = doc.TableInstanceId, [Jan] = jan.TableInstanceId, [Nov] = nov.TableInstanceId });
    }

    /// <summary>Читач/автор з грантом на проєкт і переданими правами.</summary>
    public AccessBuilder Profile(int userId, params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = userId }.Grant(ResourceKind.Project, Doc.ProjectId, GrantLevel.Write);
        foreach (var permission in permissions)
        {
            builder.Permission(permission);
        }

        return builder;
    }

    /// <summary>
    /// D-214: профіль <paramref name="reader"/> плюс шар ролі, звужений ОДНИМ періодом <paramref name="narrowedTo"/>, із
    /// забороною колонки <paramref name="columnId"/> (як призначення ролі з періодом у <c>AccessDecisionService</c>): у
    /// періоді шару колонка закрита, поза ним — видима, як була. Профіль не змінює жодного фільтра доступу, лише дані.
    /// </summary>
    public AccessProfile DeniedInPeriod(AccessBuilder reader, int columnId, int narrowedTo)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var own = reader.Build();
        var layer = new NarrowedAccess(
            SheetCodes: null,
            new PeriodKey(narrowedTo),
            new PeriodKey(narrowedTo),
            new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal) { $"{ResourceKind.Column}:{columnId}" },
            new HashSet<int>(),
            new HashSet<string>(StringComparer.Ordinal));

        return new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = $"{own.CacheKey}|d214:{columnId}@{narrowedTo}",
            UserId = own.UserId,
            SecurityStamp = own.SecurityStamp,
            Permissions = own.Permissions,
            Grants = own.Grants,
            Denies = own.Denies,
            RoleIds = own.RoleIds,
            UnscopedRoleIds = own.UnscopedRoleIds,
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [Doc.ProjectId] = new(
                    new Dictionary<string, GrantLevel>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal),
                    new HashSet<int>(), new HashSet<string>(StringComparer.Ordinal))
                {
                    Narrowed = [layer],
                },
            },
        };
    }

    /// <summary>
    /// Передумова диференційних тестів D-214: чи бачить <paramref name="profile"/> колонку в періоді перегляду і в
    /// періоді-власнику — за справжніми межами читання <see cref="AccessDecisionService"/>.
    /// </summary>
    public async Task<(bool InView, bool InOwner)> ColumnReadableAsync(
        AccessProfile profile, int columnId, int viewPeriod, int ownerPeriod)
    {
        await using var db = CreateContext();
        var router = Router(db);
        var metadata = Metadata(db);
        var scope = await Access(db, profile, metadata, router)
            .ReadScopeAsync(profile, Doc.DocumentId, CancellationToken.None);
        return (
            scope.InPeriod(new PeriodKey(viewPeriod)).CanReadColumn(columnId),
            scope.InPeriod(new PeriodKey(ownerPeriod)).CanReadColumn(columnId));
    }

    /// <summary>
    /// Правка справжнім <see cref="PatchCellsHandler"/> з екземпляра періоду <paramref name="viewPeriod"/> (як клієнт),
    /// від імені <paramref name="userId"/>. Аліаси: <c>PLAIN</c>, <c>M1</c>…<c>M12</c>.
    /// </summary>
    public async Task PatchAsync(int userId, int viewPeriod, params (string Alias, decimal Value)[] changes)
    {
        await using var db = CreateContext();
        var clock = new TestClock(Now);
        var router = Router(db);
        var metadata = Metadata(db);
        var access = Access(db, Profile(userId, "Document.View" /* PT-8 */).Build(), metadata, router);
        var user = User(userId);

        var patch = new PatchCellsHandler(
            new MonthRoutedCellStore(new NormalizedCellStore(db), router, metadata, db),
            new RowStore(db, new BulkCellLoader(_connectionString, 1000), clock, monthRouter: router),
            new DocumentStore(db), new PeriodStore(db), metadata, access,
            new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
            new MethodologyStore(db), new RegistryStore(db), new DocumentHeaderStore(db), new AuditWriter(db), new AuditReader(db),
            Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(db, clock), user, clock, new SheetEditGate(db),
            new UnitCatalog(db), monthRouter: router);

        var instance = Instances[viewPeriod];
        var rows = await new RowStore(db, new BulkCellLoader(_connectionString, 1000), clock)
            .GetRowsBatchAsync([instance], new PeriodKey(viewPeriod), CancellationToken.None);
        var version = rows[instance].Single(r => r.RowKey == RowKey).RowVersion;

        // The value on the author's screen: these tests write one row, each column in one month.
        var seen = new Dictionary<string, ExpectedCellValue>();
        foreach (var (alias, _) in changes)
        {
            var code = Codes[CodeIndex(alias)];
            seen[alias] = new ExpectedCellValue(await (
                    from cell in db.CellValues.AsNoTracking()
                    join column in db.ColumnDefs.AsNoTracking() on cell.ColumnDefId equals column.Id
                    where column.Code == code
                    orderby cell.PeriodKeyValue
                    select cell.ValueNumeric)
                .FirstOrDefaultAsync());
        }

        await patch.HandleAsync(
            new PatchCellsRequest(
                instance, viewPeriod, CellChangeOrigins.UserEdit,
                [new PatchRow(RowKey, version, [.. changes.Select(c => new PatchCell(Codes[CodeIndex(c.Alias)], c.Value, Expected: seen[c.Alias]))])]),
            CancellationToken.None);
    }

    /// <summary>
    /// ✎ B43: структурна зміна БЕЗ журналу комірок, як <c>DeleteRowHandler</c> у Q-17: м'яке видалення рядка
    /// <see cref="RowKey"/> у екземплярах <paramref name="periods"/> (справжнім <see cref="RowStore.SoftDeleteRowAsync"/>).
    /// </summary>
    public async Task SoftDeleteRowAsync(params int[] periods)
    {
        await using var db = CreateContext();
        var store = new RowStore(db, new BulkCellLoader(_connectionString, 1000), new TestClock(Now));
        foreach (var period in periods)
        {
            var rows = await store.GetRowIdsAsync(Instances[period], new PeriodKey(period), CancellationToken.None);
            if (!await store.SoftDeleteRowAsync(rows[RowKey], new PeriodKey(period), CancellationToken.None))
            {
                throw new InvalidOperationException($"Рядок {RowKey} періоду {period} не видалено.");
            }
        }
    }

    /// <summary>
    /// ✎ B43: додавання рядка з ключем <paramref name="rowKey"/> в екземпляри <paramref name="periods"/> без журналу
    /// комірок (як дзеркальне створення рядка Q-17) — справжнім <see cref="RowStore.CreateRowsBatchAsync"/>.
    /// </summary>
    public async Task AddRowAsync(string rowKey, params int[] periods)
    {
        await using var db = CreateContext();
        var store = new RowStore(db, new BulkCellLoader(_connectionString, 1000), new TestClock(Now));
        foreach (var period in periods)
        {
            var key = new PeriodKey(period);
            var ordinal = await store.GetMaxOrdinalAsync(Instances[period], key, CancellationToken.None) + 1;
            await store.CreateRowsBatchAsync(
                [new RowCreationBatch(Instances[period], key, [Ecr.Domain.ValueObjects.RowKey.Create(rowKey)], ordinal)],
                CancellationToken.None);
        }
    }

    /// <summary>
    /// ✎ B43: друга таблиця того ж аркуша (звичайна, без маршрутизації) з екземпляром жовтня й ОДНИМ рядком із ТИМ САМИМ
    /// <see cref="RowKey"/>, що й у таблиці «місяці в колонках». Викликати ДО першого читання метаданих світу.
    /// </summary>
    /// <returns>Екземпляр жовтня і його рядок.</returns>
    public async Task<(long InstanceId, long RowId)> AddTwinTableAsync()
    {
        var twin = await new TestDocumentBuilder(_connectionString)
            .AddTableAsync(Doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 2, rowCount: 1);

        await using var db = CreateContext();
        var rowId = twin.RowIds[0];
        var key = RowKey;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.TableRow SET RowKey = {key} WHERE PeriodKey = {Oct} AND Id = {rowId};");
        return (twin.TableInstanceId, rowId);
    }

    /// <summary>✎ B43: м'яке видалення рядка жовтня <paramref name="rowId"/> (будь-якої таблиці) без журналу комірок.</summary>
    public async Task SoftDeleteOctRowAsync(long rowId)
    {
        await using var db = CreateContext();
        var store = new RowStore(db, new BulkCellLoader(_connectionString, 1000), new TestClock(Now));
        if (!await store.SoftDeleteRowAsync(rowId, new PeriodKey(Oct), CancellationToken.None))
        {
            throw new InvalidOperationException($"Рядок {rowId} не видалено.");
        }
    }

    /// <summary>Роутер власності з прапором <see cref="Routing"/>.</summary>
    public MonthColumnRouter Router(EcrDbContext db)
        => new(db, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Collection:MonthColumnRouting"] = Routing ? "true" : "false",
            })
            .Build());

    /// <summary>Кеш метаданих (спільна пам'ять світу).</summary>
    public MetadataCache Metadata(EcrDbContext db) => new(_memory, db);

    /// <summary>
    /// Служба доступу: профіль — <paramref name="profile"/>, усе інше (документ, проєкт, межі читання, правка) —
    /// справжня <see cref="AccessDecisionService"/>. Фільтри доступу не підмінюються.
    /// </summary>
    public IAccessDecisionService Access(EcrDbContext db, AccessProfile profile, MetadataCache metadata, MonthColumnRouter router)
    {
        var real = new AccessDecisionService(
            db, metadata, new AccessProfileCache(_memory), new TestClock(Now), Substitute.For<ICurrentUser>(),
            new WorkflowStore(db), router);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.CanReadDocumentAsync(c.ArgAt<AccessProfile>(0), c.ArgAt<long>(1), c.ArgAt<CancellationToken>(2)));
        access.DocumentProjectIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.DocumentProjectIdAsync(c.ArgAt<long>(0), c.ArgAt<CancellationToken>(1)));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(c => real.ReadScopeAsync(c.ArgAt<AccessProfile>(0), c.ArgAt<long>(1), c.ArgAt<CancellationToken>(2)));
        access.CanEditCellsAsync(
                Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
            .Returns(c => real.CanEditCellsAsync(
                c.ArgAt<AccessProfile>(0), c.ArgAt<long>(1), c.ArgAt<PeriodKey>(2),
                c.ArgAt<IReadOnlyCollection<CellAddress>>(3), c.ArgAt<CancellationToken>(4)));
        access.CanCreateRowsAsync(
                Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(c => real.CanCreateRowsAsync(
                c.ArgAt<AccessProfile>(0), c.ArgAt<long>(1), c.ArgAt<IReadOnlyCollection<string>>(2), c.ArgAt<CancellationToken>(3)));
        return access;
    }

    /// <summary>Поточний користувач.</summary>
    public static ICurrentUser User(int userId)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        return user;
    }

    /// <summary>Контекст на базу тестів.</summary>
    public EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(_connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    /// <summary>Значення журналу без хвостових нулів (<c>7.0000</c> → <c>7</c>).</summary>
    public static string? Trim(string? value)
        => value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
            .ToString("G29", System.Globalization.CultureInfo.InvariantCulture);

    private static int CodeIndex(string alias)
        => alias == "PLAIN" ? 1 : 1 + int.Parse(alias[1..], System.Globalization.CultureInfo.InvariantCulture);
}
