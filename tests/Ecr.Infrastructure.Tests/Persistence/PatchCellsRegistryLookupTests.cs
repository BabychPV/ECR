// tests/Ecr.Infrastructure.Tests/Persistence/PatchCellsRegistryLookupTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Директива registry-lookup, PR A2: наскрізний доказ на реальному SQL
/// Server, з РЕАЛЬНИМ <see cref="RegistryStore"/> (не заглушкою) — патч
/// комірки <c>Lookup</c> із неіснуючим записом довідника має дати чисту
/// бізнес-помилку, а не сире порушення <c>FK_CellValue_Entry</c> (`Q-316`).
/// </summary>
/// <remarks>
/// Той самий прийом підміни метаданих/прав/періоду, що вже
/// <c>PatchCellsAtomicityTests</c> (Q-243): вони НЕ пишуть у транзакцію, що
/// перевіряється. `RegistryStore` — єдина залежність, чия РЕАЛЬНІСТЬ тут
/// має значення: саме вона робить запит "чи існує id" до справжньої бази.
/// </remarks>
[Collection("SqlServer")]
public sealed class PatchCellsRegistryLookupTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Патч_Lookup_комірки_з_неіснуючим_записом_дає_чисту_помилку_а_не_500()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 3, ct: CancellationToken.None);
        var realRowKey = await FirstRowKeyAsync(doc);
        var baseVersion = await RowVersionBase64Async(doc, realRowKey);

        await using var db = CreateContext();
        var clock = new FixedClock(new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc));
        var bulk = new BulkCellLoader(sql.ConnectionString, 1000);

        var handler = BuildHandler(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), new DocumentStore(db),
            new AuditWriter(db), new UnitOfWork(db), new RegistryStore(db), clock, doc);

        const long nonExistentEntryId = 999_999_999;
        var request = new PatchCellsRequest(doc.TableInstanceId, doc.PeriodKey.Value, "UserEdit",
            [new PatchRow(realRowKey, baseVersion, [new PatchCell(CodeOf(doc, 3), nonExistentEntryId)])]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.HandleAsync(request, CancellationToken.None));

        Assert.Equal("ECR-CELL-4223", error.ErrorCode);

        // ⛔ Нічого не записано: перевірка існування спрацювала ДО запису, не
        // ПІСЛЯ невдалої спроби (а раз так — жодного `SqlException` про
        // порушення FK не могло статися взагалі).
        var written = await ScalarOrNullAsync<long?>(
            $"SELECT ValueRegistryEntryId FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} " +
            $"AND TableRowId = (SELECT TOP 1 Id FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId} " +
            $"AND RowKey = '{realRowKey}') AND ColumnDefId = {doc.ColumnDefIds[2]}");
        Assert.Null(written);
    }

    /// <summary>
    /// B-02: неіснуюча одиниця в комірці <c>Unit</c> — та сама чиста відмова
    /// <c>ECR-CELL-4223</c>, що й для <c>Lookup</c>, але з ВЛАСНИМ ключем тексту,
    /// а не сире <c>FK_CellValue_Unit</c> (<c>500</c>); наявна одиниця пишеться.
    /// </summary>
    /// <remarks>
    /// ⚠ Довідник одиниць тут СПРАВЖНІЙ (<see cref="UnitCatalog"/>): предмет
    /// тесту — саме відповідь бази на питання «чи існує одиниця», і підміна
    /// довела б лише, що обробник читає свою ж заглушку.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "B-02")]
    public async Task Патч_Unit_комірки_з_неіснуючою_одиницею_дає_чисту_помилку_а_наявна_пишеться()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 3, ct: CancellationToken.None);
        var realRowKey = await FirstRowKeyAsync(doc);
        var baseVersion = await RowVersionBase64Async(doc, realRowKey);

        await using var db = CreateContext();
        var clock = new FixedClock(new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc));
        var bulk = new BulkCellLoader(sql.ConnectionString, 1000);

        var handler = BuildHandler(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), new DocumentStore(db),
            new AuditWriter(db), new UnitOfWork(db), new RegistryStore(db), clock, doc,
            CellDataType.Unit, new UnitCatalog(db));

        const int nonExistentUnitId = 999_999;
        var refused = new PatchCellsRequest(doc.TableInstanceId, doc.PeriodKey.Value, "UserEdit",
            [new PatchRow(realRowKey, baseVersion, [new PatchCell(CodeOf(doc, 3), nonExistentUnitId)])]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.HandleAsync(refused, CancellationToken.None));

        Assert.Equal("ECR-CELL-4223", error.ErrorCode);
        Assert.Equal("err.ECR-CELL-4223.missingUnit", error.Details!["messageKey"]);
        Assert.Equal("1", error.Details["cellCount"]);

        var cellSql =
            $"SELECT ValueUnitId FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} " +
            $"AND TableRowId = (SELECT TOP 1 Id FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId} " +
            $"AND RowKey = '{realRowKey}') AND ColumnDefId = {doc.ColumnDefIds[2]}";
        Assert.Null(await ScalarOrNullAsync<int?>(cellSql));

        // Контроль: наявна одиниця проходить і лягає в базу — відмова вище не
        // від того, що колонку `Unit` цей шлях не пише зовсім.
        var unitId = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await handler.HandleAsync(
            new PatchCellsRequest(doc.TableInstanceId, doc.PeriodKey.Value, "UserEdit",
                [new PatchRow(realRowKey, baseVersion, [new PatchCell(CodeOf(doc, 3), unitId)])]),
            CancellationToken.None);

        Assert.Equal(unitId, await ScalarOrNullAsync<int?>(cellSql));
    }

    private PatchCellsHandler BuildHandler(
        ICellStore cells, IRowStore rows, IDocumentStore documents, IAuditWriter audit, IUnitOfWork uow,
        IRegistryStore registries, IClock clock, TestDocument doc,
        CellDataType thirdColumnType = CellDataType.Lookup, IUnitCatalog? units = null)
    {
        var column1 = ColumnDefFor(doc, 1, CellDataType.String);
        var column2 = ColumnDefFor(doc, 2, CellDataType.Decimal);
        var lookupColumn = ColumnDefFor(doc, 3, thirdColumnType);
        if (thirdColumnType == CellDataType.Lookup)
        {
            lookupColumn.SetLookup(registryDefId: 1);
        }

        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Sheet" }), 1);
        var table = new TableDef(sheet.Id, EcrCode.Create($"TB{doc.TableDefId}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Table" }), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(table, doc.TableDefId);
        table.AddColumn(column1);
        table.AddColumn(column2);
        table.AddColumn(lookupColumn);
        sheet.AddTable(table);

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef>
            {
                [doc.ColumnDefIds[0]] = column1,
                [doc.ColumnDefIds[1]] = column2,
                [doc.ColumnDefIds[2]] = lookupColumn,
            },
            RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStateAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns((PeriodState?)PeriodState.Open);

        var access = Substitute.For<IAccessDecisionService>();
        var profile = new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = "p", UserId = 1, SecurityStamp = "s",
            Permissions = new HashSet<string> { "Registry.View", "Document.View" /* PT-8 */ },  Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
        };
        access.BuildProfileAsync(1, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        // ⛔ Рішення на КОЖНУ пару (рядок, колонка) зрізу — саме так поводиться
        // справжній `AccessDecisionService.CanEditSliceAsync` (`:280-295`:
        // подвійний цикл по рядках і колонках, без пропусків). Тут стояв
        // ПОРОЖНІЙ словник, і тест проходив лише тому, що обробник трактував
        // відсутність рішення як дозвіл (`DAT-04`). Предмет цього файлу — не
        // права, тож передумова тепер названа явно, а не отримана з дефекту.
        // ⚠ WR-03: `EnsureAccessAsync` тепер запитує лише адреси батчу через
        // `CanEditCellsAsync`, не весь зріз через `CanEditSliceAsync`.
        access.CanEditCellsAsync(
                  Arg.Any<AccessProfile>(), doc.TableInstanceId, Arg.Any<PeriodKey>(),
                  Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(doc.RowIds
                  .SelectMany(rowId => doc.ColumnDefIds
                      .Select(columnId => new CellAddress(doc.PeriodKey, rowId, columnId)))
                  .ToDictionary(address => address, _ => EditDecision.Allow()));
        access.CanCreateRowsAsync(
                  Arg.Any<AccessProfile>(), doc.TableInstanceId, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<string, NewRowAccess>());

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(1);

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetMethodologyIdsBoundToTableAsync(doc.TableDefId, Arg.Any<CancellationToken>())
                     .Returns(Task.FromResult<IReadOnlyList<int>>([]));

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new PatchCellsHandler(
            cells, rows, documents, periods, metadata, access,
            new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
            methodologies, registries, headers, audit, Substitute.For<IAuditReader>(),
            jobs, uow, user, clock, Substitute.For<ISheetEditGate>(), units ?? Substitute.For<IUnitCatalog>());
    }

    private static ColumnDef ColumnDefFor(TestDocument doc, int ordinal, CellDataType type)
    {
        var id = doc.ColumnDefIds[ordinal - 1];
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create($"C{ordinal}_{id}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = $"Col{ordinal}" }), ordinal, type);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(column, id);
        return column;
    }

    private static string CodeOf(TestDocument doc, int ordinal) => $"C{ordinal}_{doc.ColumnDefIds[ordinal - 1]}";

    private async Task<string> FirstRowKeyAsync(TestDocument doc)
        => await ScalarAsync<string>(
            $"SELECT TOP 1 RowKey FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId} ORDER BY Id");

    private async Task<string> RowVersionBase64Async(TestDocument doc, string rowKey)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT RowVersion FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId} " +
            $"AND RowKey = '{rowKey}'";
        var bytes = (byte[])(await command.ExecuteScalarAsync())!;
        return Convert.ToBase64String(bytes);
    }

    private async Task<T> ScalarAsync<T>(string sqlText)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sqlText;
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private async Task<T?> ScalarOrNullAsync<T>(string sqlText)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sqlText;
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }

    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    /// <summary>Годинник із фіксованим часом — детермінований <c>ModifiedAt</c>.</summary>
    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }
}
