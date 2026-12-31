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
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// LAND-YEAR G6 (D-494, «лише річна розкладка»): «попереднє» значення комірки, яке судить <c>C7</c> («той самий
/// вимкнений запис, що вже стоїть, проходить»), у версії <c>YearWithMonthColumns</c> читається у ВЛАСНИКА колонки, а не
/// у фізичній комірці перегляду.
/// </summary>
/// <remarks>
/// <para>
/// Світ: річний перегляд — якір 202601 (екземпляр 500, рядок 1001). <c>Permit</c> — місячна Lookup-колонка вересня:
/// власник — екземпляр 600 @ 202609 (рядок 2001, той самий RowKey). У власника вже стоїть запис 5, який відтоді
/// вимкнули; фізична комірка перегляду порожня (саме так зберігає Q-17). Користувач повторює те саме значення
/// (undo, вставка, імпорт незміненої книги) — це не новий вибір.
/// </para>
/// <para>
/// ⛔ Мутація (локально, не комітити): у <c>PatchCellsHandler.ReadPreviousValuesAsync</c> лишити лише
/// <c>cellStore.ReadCellsAsync(addressesToWrite)</c> — річний тест червоніє (<c>inactiveEntry</c>), контролі зелені.
/// </para>
/// </remarks>
public sealed class PatchCellsYearLayoutPreviousTests
{
    private const long ViewInstance = 500;
    private const long OwnerInstance = 600;
    private const long DocumentId = 700;
    private const int ViewPeriod = 202601;
    private const int OwnerPeriod = 202609;
    private const int LookupColumnId = 12;
    private const long ViewRow = 1001;
    private const long OwnerRow = 2001;
    private const long EntryId = 5;
    private const string RowKeyValue = "7001001";

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly IDocumentHeaderStore _headers = Substitute.For<IDocumentHeaderStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly FakePermitGroupResolver _groups = new();
    private readonly ColumnDef _lookup;

    public PatchCellsYearLayoutPreviousTests()
    {
        _lookup = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Permit_M09"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Permit" }), 1, CellDataType.Lookup);
        _lookup.SetLookup(registryDefId: 1);
        _lookup.SetMonth(true, 9);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(_lookup, LookupColumnId);

        var sheet = new SheetDef(
            templateVersionId: 2, EcrCode.Create("Land"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Land" }), 1);
        var table = new TableDef(
            sheetDefId: 1, EcrCode.Create("Main"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(table, 3);
        table.AddColumn(_lookup);
        sheet.AddTable(table);

        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            TemplateVersionId: 2, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef> { [LookupColumnId] = _lookup },
            RowsByKey: new Dictionary<(int, string), RowDef>()));

        _clock.UtcNow.Returns(new DateTime(2026, 11, 13, 9, 0, 0, DateTimeKind.Utc));
        _user.UserId.Returns(9);
        _rows.ResolveTableInstanceAsync(ViewInstance, Arg.Any<CancellationToken>())
             .Returns(new TableInstanceRef(ViewInstance, DocumentId, TableDefId: 3, TemplateVersionId: 2, PeriodKey: ViewPeriod));
        _rows.GetRowsAsync(ViewInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new List<RowState> { new(RowKeyValue, ViewRow, "0x0A", IsOrphaned: false) });
        _rows.GetRowIdsAsync(ViewInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { [RowKeyValue] = ViewRow });
        _rows.GetTableInstancesOfTableInYearAsync(DocumentId, 3, 2026, Arg.Any<CancellationToken>())
             .Returns(new List<TableInstanceRef>
             {
                 new(ViewInstance, DocumentId, 3, 2, ViewPeriod),
                 new(OwnerInstance, DocumentId, 3, 2, OwnerPeriod),
             });
        _rows.GetRowIdsAsync(OwnerInstance, PeriodKey.Parse(OwnerPeriod), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { [RowKeyValue] = OwnerRow });

        _methodologies.GetMethodologyIdsBoundToTableAsync(3, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<int>>([]));
        _headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, ExpressionValue>());
        _periods.FindPeriodBoundsAsync(DocumentId, ViewPeriod, Arg.Any<CancellationToken>())
                .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = "p1", UserId = 9, SecurityStamp = "s",
            Permissions = new HashSet<string> { "Registry.View", "Document.View" /* PT-8 */ }, Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
        });
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Allow());
        _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), ViewInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(call => call.ArgAt<IReadOnlyCollection<CellAddress>>(3)
                   .ToDictionary(a => a, _ => EditDecision.Allow()));

        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        // Запис 5 вимкнений після того, як його обрали.
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                   .Returns(new List<RegistryEntryStanding> { new(EntryId, 1, IsActive: false, IsDeleted: false, null, null) });

        // Фізичне сховище: значення лише у власника (202609); комірка перегляду (202601) порожня.
        var stored = new Dictionary<CellAddress, CellValueData>
        {
            [new CellAddress(PeriodKey.Parse(OwnerPeriod), OwnerRow, LookupColumnId)] = new() { ValueRegistryEntryId = EntryId },
        };
        _cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(call => (IReadOnlyDictionary<CellAddress, CellValueData>)call.ArgAt<IReadOnlyCollection<CellAddress>>(0)
                  .Where(stored.ContainsKey)
                  .Distinct()
                  .ToDictionary(a => a, a => stored[a]));
    }

    /// <summary>Роутер: місячна колонка вересня має власника 202609; <paramref name="yearLayout"/> — розкладка версії.</summary>
    private IMonthColumnRouter Router(bool yearLayout)
    {
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.RoutesComputedVersion(2).Returns(yearLayout);
        router.GetDocumentAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(new MonthRoutingDocument(DocumentId, 1, 2));
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
        router.ForeignColumnsAsync(
                  Arg.Any<MonthRoutingDocument>(), Arg.Any<TableDef>(), PeriodKey.Parse(ViewPeriod), Arg.Any<CancellationToken>())
              .Returns((IReadOnlyList<ForeignColumn>)[new ForeignColumn(_lookup, PeriodKey.Parse(OwnerPeriod))]);
        router.OwnerPeriodAsync(
                  Arg.Any<MonthRoutingDocument>(), Arg.Any<TableDef>(), Arg.Any<ColumnDef>(), Arg.Any<PeriodKey>(),
                  Arg.Any<CancellationToken>())
              .Returns(call => call.ArgAt<ColumnDef>(2).Id == LookupColumnId
                  ? PeriodKey.Parse(OwnerPeriod)
                  : call.ArgAt<PeriodKey>(3));
        return router;
    }

    private PatchCellsHandler Handler(IMonthColumnRouter router)
        => new(_cells, _rows, Substitute.For<IDocumentStore>(), _periods, _metadata, _access,
               new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
               _methodologies, _registries, _headers, Substitute.For<IAuditWriter>(),
               Substitute.For<IAuditReader>(), Substitute.For<IBackgroundJobScheduler>(), _uow, _user, _clock,
               Substitute.For<ISheetEditGate>(), Substitute.For<IUnitCatalog>(), groups: _groups, monthRouter: router);

    private Task<PatchCellsResponse> Write(IMonthColumnRouter router)
        => Handler(router).HandleAsync(
            new PatchCellsRequest(ViewInstance, ViewPeriod, "UserEdit",
                [new PatchRow(RowKeyValue, "0x0A", [new PatchCell("Permit_M09", EntryId, Expected: new ExpectedCellValue(EntryId))])]),
            CancellationToken.None);

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "D-474")] [Trait("Finding", "C7")]
    public async Task Річна_розкладка_той_самий_вимкнений_запис_у_власника_проходить_і_нічого_не_пише()
    {
        var response = await Write(Router(yearLayout: true));

        Assert.Equal(1, response.AppliedCells);
        Assert.Equal("0x0A", response.RowVersions[RowKeyValue]);

        // The month that keeps the cell holds this record already: no row of either month is claimed, touched or written.
        await _cells.Received(1).ApplyBatchAsync(
            Arg.Is<IReadOnlyCollection<CellChangeSet>>(sets => sets.All(
                s => s.TableInstanceId == ViewInstance && s.Upserts.Count == 0 && s.Deletes.Count == 0
                     && s.TouchedRowIds.Count == 0 && s.ExpectedRowVersions!.Count == 0)),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Контроль D-494: версія <c>PerMonthCopies</c> під прапором Q-17 — «попереднє» фізичне, як до G6: той самий
    /// вимкнений запис відхиляється (порожня комірка перегляду), і жодного читання екземплярів року до відмови.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "D-474")] [Trait("Finding", "C7")]
    public async Task Контроль_PerMonthCopies_попереднє_фізичне_без_запитів_власника()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Write(Router(yearLayout: false)));

        Assert.Equal("err.ECR-CELL-4223.inactiveEntry", error.Details!["messageKey"]);
        await _rows.DidNotReceive().GetTableInstancesOfTableInYearAsync(
            Arg.Any<long>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _rows.DidNotReceive().GetRowIdsAsync(OwnerInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await _cells.Received(1).ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Контроль кількості запитів PerMonthCopies на успішному записі (активний запис): читання власників — лише одне,
    /// у самому записі (<c>RouteForeignOwnersAsync</c>), як до G6.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "D-474")]
    public async Task Контроль_PerMonthCopies_успішний_запис_не_додає_запитів_власника()
    {
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                   .Returns(new List<RegistryEntryStanding> { new(EntryId + 1, 1, IsActive: true, IsDeleted: false, null, null) });

        var response = await Handler(Router(yearLayout: false)).HandleAsync(
            new PatchCellsRequest(ViewInstance, ViewPeriod, "UserEdit",
                [new PatchRow(RowKeyValue, "0x0A", [new PatchCell("Permit_M09", EntryId + 1, Expected: new ExpectedCellValue(EntryId))])]),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        await _rows.Received(1).GetTableInstancesOfTableInYearAsync(
            DocumentId, 3, 2026, Arg.Any<CancellationToken>());
        await _rows.Received(1).GetRowIdsAsync(OwnerInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Two routed tables in one package are two writes of one transaction: the rows of both are named before the first of them,
    /// so no row is asked for after a cell (deadlock with the first calculation of the same rows).
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Finding", "fx-first-calculation-deadlock-with-edit")]
    public async Task A_package_of_two_routed_tables_names_the_rows_of_both_before_the_first_write()
    {
        const long secondInstance = 501;
        const long secondRow = 1002;
        const int secondPeriod = 202602;
        _rows.ResolveTableInstanceAsync(secondInstance, Arg.Any<CancellationToken>())
             .Returns(new TableInstanceRef(secondInstance, DocumentId, TableDefId: 3, TemplateVersionId: 2, PeriodKey: secondPeriod));
        _rows.GetRowsAsync(secondInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new List<RowState> { new(RowKeyValue, secondRow, "0x0B", IsOrphaned: false) });
        _rows.GetRowIdsAsync(secondInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { [RowKeyValue] = secondRow });
        _periods.FindPeriodBoundsAsync(DocumentId, secondPeriod, Arg.Any<CancellationToken>())
                .Returns(new PeriodBounds(new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)));
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                   .Returns(new List<RegistryEntryStanding> { new(EntryId + 1, 1, IsActive: true, IsDeleted: false, null, null) });
        var rowsOf = new Dictionary<long, IReadOnlyList<RowState>>
        {
            [ViewInstance] = [new(RowKeyValue, ViewRow, "0x0A", IsOrphaned: false)],
            [secondInstance] = [new(RowKeyValue, secondRow, "0x0B", IsOrphaned: false)],
        };
        _rows.GetRowsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(call => (IReadOnlyDictionary<long, IReadOnlyList<RowState>>)call.ArgAt<IReadOnlyList<long>>(0)
                 .ToDictionary(id => id, id => rowsOf[id]));
        _access.CanEditCellsBatchAsync(
                   Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<CellsAccessRequest>>(), Arg.Any<CancellationToken>())
               .Returns(call => (IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>>)call
                   .ArgAt<IReadOnlyCollection<CellsAccessRequest>>(1)
                   .ToDictionary(
                       r => r.TableInstanceId,
                       r => (IReadOnlyDictionary<CellAddress, EditDecision>)r.Addresses.ToDictionary(a => a, _ => EditDecision.Allow())));
        var router = Router(yearLayout: true);
        router.ForeignColumnsAsync(
                  Arg.Any<MonthRoutingDocument>(), Arg.Any<TableDef>(), PeriodKey.Parse(secondPeriod), Arg.Any<CancellationToken>())
              .Returns((IReadOnlyList<ForeignColumn>)[new ForeignColumn(_lookup, PeriodKey.Parse(OwnerPeriod))]);

        var steps = new List<string>();
        _cells.When(c => c.PlanRows(Arg.Any<IEnumerable<(int, long)>>(), true))
              .Do(call => steps.Add("rows " + string.Join(' ', call.ArgAt<IEnumerable<(int, long)>>(0).Select(r => r.Item2).Distinct().Order())));
        _cells.When(c => c.ApplyBatchAsync(Arg.Any<IReadOnlyCollection<CellChangeSet>>(), Arg.Any<CancellationToken>()))
              .Do(_ => steps.Add("write"));

        PatchCellsRequest Request(long instance, int period, string version) => new(instance, period, "UserEdit",
            [new PatchRow(RowKeyValue, version, [new PatchCell("Permit_M09", EntryId + 1, Expected: new ExpectedCellValue(EntryId))])]);
        var outcomes = await Handler(router).HandleManyAsync(
            [Request(ViewInstance, ViewPeriod, "0x0A"), Request(secondInstance, secondPeriod, "0x0B")], CancellationToken.None);

        Assert.All(outcomes, o => Assert.Null(o.Refusal));
        Assert.Equal([$"rows {ViewRow} {secondRow} {OwnerRow}", "write", "write"], steps);
    }
}
