// src/Ecr.Application/Sources/CellBindings/CellBindingHandlers.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Sources.CellBindings;

/// <summary>
/// ✎ D-603: прив'язки таблиці шаблону й межі вікна на рік. Право <c>Integration.View</c> або <c>Integration.Manage</c>.
/// </summary>
/// <param name="store">Сховище прив'язок.</param>
/// <param name="access">Рішення доступу.</param>
/// <param name="currentUser">Поточний користувач.</param>
public sealed class ListCellBindingsHandler(
    ICellSourceBindingStore store, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Чинні прив'язки таблиці — один запит; порожньо — перевірка, що таблиця є (інакше 404).</summary>
    /// <param name="tableDefId">Таблиця шаблону.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<CellBindingDto>> ListAsync(int tableDefId, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAnyAsync(access, currentUser, [ListDataSourcesHandler.Permission, SaveDataSourceHandler.Permission], ct)
            .ConfigureAwait(false);

        var rows = await store.ListActiveAsync(tableDefId, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            // ⚠ Другий запит — лише коли прив'язок немає: «таблиці нема» і «прив'язок нема» мусять відрізнятися.
            await CellBindingSupport.RequireTableAsync(store, tableDefId, ct).ConfigureAwait(false);
        }

        return [.. rows.Select(CellBindingSupport.ToDto)];
    }

    /// <summary>Межі вікна для 12 місяців року в поясі проєкту таблиці — те саме правило, що в синку.</summary>
    /// <param name="request">Рік, вікно, таблиця (для поясу).</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CellWindowPreviewDto> PreviewAsync(CellWindowPreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await PermissionCheck
            .RequireAnyAsync(access, currentUser, [ListDataSourcesHandler.Permission, SaveDataSourceHandler.Permission], ct)
            .ConfigureAwait(false);

        if (request.Year is < CellBindingSupport.MinYear or > CellBindingSupport.MaxYear)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Рік прев'ю вікна — {CellBindingSupport.MinYear}…{CellBindingSupport.MaxYear}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.cellWindowPreviewYear",
                    ["min"] = CellBindingSupport.MinYear,
                    ["max"] = CellBindingSupport.MaxYear,
                });
        }

        var spec = CellBindingSupport.ToSpec(request.Window);
        if (request.TableDefId is { } tableDefId)
        {
            await CellBindingSupport.RequireTableAsync(store, tableDefId, ct).ConfigureAwait(false);
        }

        var zone = await CellBindingSupport.TimeZoneOfAsync(store, request.TableDefId, ct).ConfigureAwait(false);
        return CellBindingSupport.Preview(request.Year, spec, zone);
    }
}

/// <summary>
/// ✎ D-603: прив'язує кілька місячних колонок одного рядка до одного тега PI — N прив'язок однією транзакцією.
/// Право <c>Integration.Manage</c> і грант <c>Manage</c> на кожен проєкт, що використовує таблицю.
/// </summary>
/// <remarks>
/// ⚠ Порядок — як у <see cref="CreateRowWindowMapHandler"/>: право першим, усі перевірки — до запису, слід у журналі
/// структурних змін — в одній транзакції із записом. Тег збирає наявний мапінг пари (сутність, поле) — <c>UQ_EntityFieldMap</c>
/// дає рівно один; немає — заводиться «сирий» (без адресата, <c>TargetRowKey NULL</c>, легально за <c>D-118</c>) на першу
/// колонку запиту з одиницею колонки (як <c>CreateEntityFieldMapHandler</c>, F1-02).
/// <para>
/// ⛔ Відмови: колонка-формула — <c>409 bindingTargetIsFormula</c>; комірку вже адресує мапінг поля —
/// <c>409 bindingTargetHasLegacyMap</c>; не місячна/не числова колонка —
/// <c>422 bindingNotMonthColumn</c>/<c>bindingTargetNotNumeric</c>; вікно — <c>422 cellWindow.*</c>; комірку вже займає
/// чинна прив'язка — <c>409 bindingCellTaken</c>. A table kept once a year takes a column without a month too.
/// </para>
/// </remarks>
public sealed class CreateCellBindingsHandler(
    ICellSourceBindingStore store,
    IFieldMapConversionStore humanCells,
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    ICellSourceCatalog? cellSources = null,
    IMonthColumnRouter? monthRouter = null,
    ICellFillers? fillers = null,
    IMaterializationScheduler? materialization = null)
{
    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "CreateCellSourceBinding";

    /// <summary>Операція журналу для «сирого» мапінгу, заведеного разом із прив'язками.</summary>
    public const string FieldMapAuditOperation = "CreateEntityFieldMap";

    /// <summary>Audit operation: a field collected without units took the unit of the cell it is bound to.</summary>
    public const string FieldMapUnitAuditOperation = "DeclareEntityFieldMapUnit";

    /// <summary>The reason in the mark of a number that was there before the binding (shown in the hint of the cell).</summary>
    public const string ManualReason = "Entered before the cell was bound to PI";

    /// <summary>Прив'язує колонки рядка (або лише показує, що вийшло б, — <c>dryRun</c>).</summary>
    /// <param name="command">Рядок, колонки, тег, згортка, вікно.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CreateCellBindingsResult> HandleAsync(CreateCellBindingsCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct)
            .ConfigureAwait(false);

        var rowKey = command.RowKey?.Trim() ?? string.Empty;
        var sourceField = command.SourceField?.Trim() ?? string.Empty;
        var columnIds = command.ColumnDefIds ?? [];
        if (rowKey.Length is 0 or > CellSourceBinding.MaxRowKeyLength
            || sourceField.Length is 0 or > 200
            || columnIds.Count is 0 or > CellBindingSupport.MaxColumns
            || columnIds.Distinct().Count() != columnIds.Count)
        {
            throw CellBindingSupport.RequestInvalid(
                "Потрібні ключ рядка (до 100 знаків), поле джерела (до 200) і від 1 до 12 різних колонок.");
        }

        CellBindingSupport.RequireAggregation(command.Aggregation);
        var window = CellBindingSupport.ToSpec(command.Window);

        var columns = await store.FindColumnsAsync(columnIds, ct).ConfigureAwait(false);
        foreach (var id in columnIds.Where(id => !columns.ContainsKey(id)))
        {
            throw new NotFoundException(
                ErrorCodes.EntityFieldMapTargetNotFound,
                $"Колонки {id} немає, або її видалено.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0405.column",
                    ["columnDefId"] = id.ToString(CultureInfo.InvariantCulture),
                });
        }

        var ordered = columnIds.Select(id => columns[id]).ToList();
        var tableDefId = ordered[0].TableDefId;
        if (ordered.Any(c => c.TableDefId != tableDefId))
        {
            throw new BusinessRuleException(
                ErrorCodes.SourceUnitChanged,
                "Прив'язка рядка — колонки однієї таблиці.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.bindingColumnsNotOneTable",
                    ["tableDefId"] = tableDefId.ToString(CultureInfo.InvariantCulture),
                });
        }

        var table = await CellBindingSupport.RequireTableAsync(store, tableDefId, ct).ConfigureAwait(false);

        // ✎ D-603 (хвіст A): відмова про КОЛОНКУ в пробному запуску не зупиняє перевірку — її записано колонці, решту
        // перевірено далі; запис (не dryRun) — усе або нічого, тож перша відмова, як і досі, — виняток.
        var refusals = new Dictionary<int, BusinessRuleException>();
        void Refuse(int columnId, BusinessRuleException refusal)
        {
            if (!command.DryRun)
            {
                throw refusal;
            }

            refusals.TryAdd(columnId, refusal);
        }

        var yearTable = CellBindingSupport.IsYearTable(monthRouter, table);
        foreach (var column in ordered)
        {
            if (CellBindingSupport.BindableColumnRefusal(column, yearTable) is { } refusal)
            {
                Refuse(column.Id, refusal);
            }
        }

        // Усі колонки — однієї таблиці, тож і проєкти в них ті самі: досить однієї перевірки.
        await ColumnProjectGrants.RequireManageAsync(sources, profile, ordered[0].Id, ct).ConfigureAwait(false);

        // A binding is of the template and acts in all its documents. A key that is not in the template is, in a fixed table, no row at all;
        // elsewhere it is a row a person added in one document, and the collection would create it in all the others.
        if (!await store.TemplateRowExistsAsync(tableDefId, rowKey, ct).ConfigureAwait(false))
        {
            throw table.RowMode == TableRowMode.Fixed
                ? new BusinessRuleException(
                    ErrorCodes.SourceUnitChanged,
                    $"Рядка «{rowKey}» немає в шаблоні таблиці.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-INT-0422.bindingRowNotFound",
                        ["rowKey"] = rowKey,
                    })
                : new BusinessRuleException(
                    ErrorCodes.SourceUnitChanged,
                    $"Row \"{rowKey}\" was added in one document and is not in the template: a binding would bring it to all documents.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-INT-0422.bindingDocumentRow",
                        ["rowKey"] = rowKey,
                    });
        }

        _ = await sources.FindSourceEntityAsync(command.SourceEntityId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {command.SourceEntityId} немає або вона вимкнена.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = command.SourceEntityId.ToString(CultureInfo.InvariantCulture),
                });

        // Обидві перевірки — одним запитом на всі колонки (без запиту на місяць).
        var legacy = await store.LegacyMappedColumnsAsync(columnIds, rowKey, ct).ConfigureAwait(false);
        foreach (var id in columnIds.Where(legacy.Contains))
        {
            Refuse(id, LegacyMapped(columns[id].Code, rowKey));
        }

        var taken = await store.TakenColumnsAsync(columnIds, rowKey, ct).ConfigureAwait(false);
        foreach (var id in columnIds.Where(taken.Contains))
        {
            Refuse(id, CellTaken(columns[id].Code, rowKey));
        }

        // The rest: a formula of the row or of the cell, and the time windows of the rows. A column refused above keeps its first refusal.
        foreach (var filler in fillers is null ? [] : await fillers.FindAsync(columnIds, rowKey, ct).ConfigureAwait(false))
        {
            Refuse(filler.ColumnDefId, SameAsBefore(filler, rowKey) ?? CellFillerRefusals.Of(filler, rowKey));
        }

        var checks = ordered.Select(c => ColumnCheck(c, refusals.GetValueOrDefault(c.Id))).ToList();
        var passing = ordered.Where(c => !refusals.ContainsKey(c.Id)).ToList();

        var existingMap = await store.FindFieldMapAsync(command.SourceEntityId, sourceField, ct).ConfigureAwait(false);
        var newField = existingMap is null && !command.DryRun;

        var userId = EntityFieldMapLifecycle.RequireUserId(currentUser);
        var now = clock.UtcNow;
        var allowManual = command.AllowManualOverride ?? true;
        var zone = await CellBindingSupport.TimeZoneOfAsync(store, tableDefId, ct).ConfigureAwait(false);
        var preview = CellBindingSupport.Preview(CurrentYear(now, zone), window, zone);

        List<CellSourceBinding> Build(int mapId) => [.. passing.Select(c => CellSourceBinding.Create(
            mapId, tableDefId, c.Id, rowKey, command.Aggregation, command.IsStep, window, allowManual, userId, now))];

        IReadOnlyList<ConvertedCellTarget> Targets(List<CellSourceBinding>? made) =>
            [.. passing.Select((c, i) => new ConvertedCellTarget(made is null ? 0 : made[i].Id, tableDefId, c.Id, rowKey))];

        if (command.DryRun)
        {
            var entered = await humanCells.CountHumanCellsAsync(Targets(null), ct).ConfigureAwait(false);
            return Result(
                dryRun: true,
                new CellBindingFieldMapDto(existingMap?.Id, command.SourceEntityId, sourceField, existingMap is null, existingMap?.IsActive ?? true),
                Build(existingMap?.Id ?? 0),
                passing,
                command.SourceEntityId,
                sourceField,
                preview,
                checks,
                entered.Values.Sum());
        }

        List<CellSourceBinding> created = [];
        var map = existingMap;
        var kept = 0;

        // The points of a field that is collected already are here; the next collection reads only its own last days.
        var collected = !newField;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // Asked once more, now under the lock: somebody may have set up another filler since the answer above.
            await CellFillerRefusals.HoldFreeAsync(
                fillers, columnIds, rowKey, static _ => true, innerCt,
                (found, _) => Task.FromResult(found.Select(f => SameAsBefore(f, rowKey)).FirstOrDefault(r => r is not null))).ConfigureAwait(false);
            if (newField)
            {
                // Made here, not before: after a lost deadlock the transaction runs again, and a mapping saved once already keeps the number of the
                // first attempt, with which it cannot be added a second time.
                map = await sources.AddFieldMapAsync(
                        await RawMapAsync(command.SourceEntityId, sourceField, ordered[0], rowKey, innerCt).ConfigureAwait(false), innerCt).ConfigureAwait(false);
                await IntegrationConfigAudit.WriteAsync(
                    audit, clock, currentUser, IntegrationConfigAudit.FieldMapType, map.Id, FieldMapAuditOperation,
                    oldJson: null, newJson: IntegrationConfigAudit.Snapshot(map),
                    reason: IntegrationConfigAudit.Reason("integrationAudit.fieldMapCreated", ("field", map.SourceField), ("entity", map.SourceEntityId)),
                    innerCt).ConfigureAwait(false);
            }
            else if (existingMap is { TargetKind: FieldTargetKind.Column, SourceUnitId: null, TargetUnitId: null, TargetRowKey: null })
            {
                await DeclareUnitAsync(existingMap.Id, ordered[0], rowKey, innerCt).ConfigureAwait(false);
            }

            created = Build(map!.Id);
            await store.AddRangeAsync(created, innerCt).ConfigureAwait(false);

            // What a person entered before the binding stays: without the mark the first run would write over it.
            var marked = await humanCells.KeepHumanCellsAsManualAsync(Targets(created), ManualReason, userId, now, innerCt).ConfigureAwait(false);
            kept = marked.Values.Sum();

            for (var i = 0; i < created.Count; i++)
            {
                var dto = CellBindingSupport.ToDto(created[i], passing[i].Code, passing[i].MonthNumber, command.SourceEntityId, sourceField);
                await IntegrationConfigAudit.WriteAsync(
                    audit, clock, currentUser, IntegrationConfigAudit.CellBindingType, created[i].Id, AuditOperation,
                    oldJson: null, newJson: IntegrationConfigAudit.Snapshot(dto),
                    reason: IntegrationConfigAudit.Reason(
                        "integrationAudit.cellBindingCreated", ("column", passing[i].Code), ("row", rowKey), ("field", sourceField)),
                    innerCt).ConfigureAwait(false);
            }

            if (collected && materialization is { EnlistsInCallerTransaction: true })
            {
                await materialization.EnqueueAfterBindingChangeAsync([.. created.Select(b => b.Id)], innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        // ✎ D-603 (крок 5): нова прив'язка діє на доступ і зріз одразу — кеш прив'язок версії скинуто після коміту.
        await (cellSources?.InvalidateTableAsync(tableDefId, ct) ?? Task.CompletedTask).ConfigureAwait(false);
        if (collected && materialization is { EnlistsInCallerTransaction: false })
        {
            await materialization.EnqueueAfterBindingChangeAsync([.. created.Select(b => b.Id)], ct).ConfigureAwait(false);
        }

        return Result(
            dryRun: false,
            new CellBindingFieldMapDto(map!.Id, command.SourceEntityId, sourceField, newField, map.IsActive),
            created,
            passing,
            command.SourceEntityId,
            sourceField,
            preview,
            checks,
            kept);
    }

    /// <summary>Відмова «комірку вже займає чинна прив'язка» — <c>409 ECR-INT-0409 bindingCellTaken</c>.</summary>
    /// <param name="column">Код колонки.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    public static BusinessRuleException CellTaken(string column, string rowKey)
        => new(
            ErrorCodes.EntityFieldMapStateConflict,
            $"Комірку «{column}» рядка «{rowKey}» уже прив'язано до PI.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0409.bindingCellTaken",
                ["column"] = column,
                ["rowKey"] = rowKey,
            });

    /// <summary>
    /// A binding or a mapping saved after the two checks above is refused in their words, not in the general ones; <c>null</c> - something else.
    /// </summary>
    private static BusinessRuleException? SameAsBefore(CellFiller filler, string rowKey)
        => filler.Kind switch
        {
            CellFillerKind.Binding => CellTaken(filler.Column, rowKey),
            CellFillerKind.Mapping => LegacyMapped(filler.Column, rowKey),
            _ => null,
        };

    /// <summary>«Сирий» мапінг пари: адресат — перша колонка, рядка немає (не матеріалізується); одиниці — колонки, а без неї — рядка.</summary>
    private async Task<EntityFieldMap> RawMapAsync(int sourceEntityId, string sourceField, ColumnDef column, string rowKey, CancellationToken ct)
    {
        var map = EntityFieldMap.ToColumn(sourceEntityId, sourceField, column.Id);
        if (await UnitOfCellAsync(column, rowKey, ct).ConfigureAwait(false) is { } unitId)
        {
            // F1-02: оголошення одиниці колонки — перший збір звірить її з UOM атрибута (ФВ-16.9).
            map.SetUnits(unitId, unitId);
        }

        return map;
    }

    private async Task<int?> UnitOfCellAsync(ColumnDef column, string rowKey, CancellationToken ct)
        => await sources.FindColumnUnitIdAsync(column.Id, ct).ConfigureAwait(false)
           ?? await store.FindRowUnitIdAsync(column.TableDefId, rowKey, ct).ConfigureAwait(false);

    /// <summary>
    /// A field that is collected already, without units, and fills no cell yet takes the unit of the cell, as a new one does: without it the
    /// number of the source would land as it is. A field that fills other cells or a registry keeps its units: they would change there too.
    /// </summary>
    private async Task DeclareUnitAsync(int fieldMapId, ColumnDef column, string rowKey, CancellationToken ct)
    {
        if (await UnitOfCellAsync(column, rowKey, ct).ConfigureAwait(false) is not { } unitId
            || await store.FieldMapHasBindingsAsync(fieldMapId, ct).ConfigureAwait(false)
            || await sources.FindFieldMapAsync(fieldMapId, ct).ConfigureAwait(false)
                is not { TargetKind: FieldTargetKind.Column, SourceUnitId: null, TargetUnitId: null, TargetRowKey: null } map)
        {
            return;
        }

        var before = IntegrationConfigAudit.Snapshot(map);
        map.SetUnits(unitId, unitId);
        await store.SaveAsync(ct).ConfigureAwait(false);
        await IntegrationConfigAudit.WriteAsync(
            audit, clock, currentUser, IntegrationConfigAudit.FieldMapType, map.Id, FieldMapUnitAuditOperation,
            before, IntegrationConfigAudit.Snapshot(map),
            IntegrationConfigAudit.Reason("integrationAudit.fieldMapUnitAccepted", ("field", map.SourceField)),
            ct).ConfigureAwait(false);
    }

    private static int CurrentYear(DateTime utcNow, string zoneId)
        => TimeZoneInfo.ConvertTimeFromUtc(utcNow, SiteTimeZone.Create(zoneId).ToTimeZoneInfo()).Year;

    private static CreateCellBindingsResult Result(
        bool dryRun,
        CellBindingFieldMapDto fieldMap,
        List<CellSourceBinding> bindings,
        List<ColumnDef> columns,
        int sourceEntityId,
        string sourceField,
        CellWindowPreviewDto preview,
        List<CellBindingColumnCheckDto> checks,
        int manualCells)
        => new(
            dryRun,
            fieldMap,
            [.. bindings.Select((b, i) => CellBindingSupport.ToDto(b, columns[i].Code, columns[i].MonthNumber, sourceEntityId, sourceField))],
            preview,
            checks,
            manualCells);

    /// <summary>Підсумок колонки: пройшла або відмова з кодом, ключем і рядковими параметрами тексту.</summary>
    private static CellBindingColumnCheckDto ColumnCheck(ColumnDef column, BusinessRuleException? refusal)
    {
        if (refusal is null)
        {
            return new(column.Id, column.Code, column.MonthNumber, Ok: true, ErrorCode: null, MessageKey: null, Params: null);
        }

        var details = refusal.Details ?? new Dictionary<string, object?>();
        var parameters = details
            .Where(d => d.Key != "messageKey" && d.Value is not null)
            .ToDictionary(d => d.Key, d => Convert.ToString(d.Value, CultureInfo.InvariantCulture) ?? string.Empty, StringComparer.Ordinal);

        return new(
            column.Id,
            column.Code,
            column.MonthNumber,
            Ok: false,
            refusal.ErrorCode,
            details.GetValueOrDefault("messageKey") as string,
            parameters);
    }

    /// <summary>Відмова «комірку вже наповнює мапінг поля» — <c>409 ECR-INT-0409 bindingTargetHasLegacyMap</c>.</summary>
    private static BusinessRuleException LegacyMapped(string column, string rowKey)
        => new(
            ErrorCodes.EntityFieldMapStateConflict,
            $"Column \"{column}\", row \"{rowKey}\" is already filled by a mapping of a source field: "
            + "one with data is converted to a binding, and the binding is removed.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0409.bindingTargetHasLegacyMap",
                ["column"] = column,
                ["rowKey"] = rowKey,
            });
}

/// <summary>
/// ✎ D-603: змінює згортку, форму ряду, вікно й дозвіл ручного значення прив'язки. Право <c>Integration.Manage</c> і
/// грант <c>Manage</c> на проєкти таблиці; <c>rowVersion</c> — оптимістичне блокування.
/// </summary>
public sealed class UpdateCellBindingHandler(
    ICellSourceBindingStore store,
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    ICellSourceCatalog? cellSources = null,
    IMaterializationScheduler? materialization = null)
{
    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "UpdateCellSourceBinding";

    /// <summary>Змінює прив'язку.</summary>
    /// <param name="id">Прив'язка.</param>
    /// <param name="command">Нові налаштування.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CellBindingDto> HandleAsync(int id, UpdateCellBindingCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct)
            .ConfigureAwait(false);

        var binding = await CellBindingSupport.RequireActiveAsync(store, id, ct).ConfigureAwait(false);
        await ColumnProjectGrants.RequireManageAsync(sources, profile, binding.ColumnDefId, ct).ConfigureAwait(false);

        if (command.RowVersion is { } expected
            && !string.Equals(expected, Convert.ToHexString(binding.RowVersion), StringComparison.OrdinalIgnoreCase))
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.EntityFieldMapStateConflict,
                $"Прив'язку комірки {id} змінили після того, як ви її прочитали.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.cellBindingConcurrency",
                    ["cellBindingId"] = id.ToString(CultureInfo.InvariantCulture),
                });
        }

        CellBindingSupport.RequireAggregation(command.Aggregation);
        var window = CellBindingSupport.ToSpec(command.Window);

        var row = await store.FindRowAsync(id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Прив'язка {id} зникла між двома читаннями.");
        var old = IntegrationConfigAudit.Snapshot(CellBindingSupport.ToDto(row));

        var before = Rule(binding);
        var now = clock.UtcNow;
        binding.ChangeFold(command.Aggregation, command.IsStep, now);
        binding.ChangeWindow(window, now);
        binding.SetAllowManualOverride(command.AllowManualOverride, now);

        // The permission to type over the number does not change it.
        var refold = before != Rule(binding);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await store.SaveAsync(innerCt).ConfigureAwait(false);
            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.CellBindingType, id, AuditOperation,
                old, IntegrationConfigAudit.Snapshot(CellBindingSupport.ToDto(binding, row.ColumnCode, row.MonthNumber, row.SourceEntityId, row.SourceField)),
                IntegrationConfigAudit.Reason("integrationAudit.cellBindingChanged", ("column", row.ColumnCode), ("row", binding.RowKey)),
                innerCt).ConfigureAwait(false);
            if (refold && materialization is { EnlistsInCallerTransaction: true })
            {
                await materialization.EnqueueAfterBindingChangeAsync([id], innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        // ✎ D-603 (крок 5): дозвіл ручного значення діє на доступ одразу.
        await (cellSources?.InvalidateTableAsync(binding.TableDefId, ct) ?? Task.CompletedTask).ConfigureAwait(false);
        if (refold && materialization is { EnlistsInCallerTransaction: false })
        {
            await materialization.EnqueueAfterBindingChangeAsync([id], ct).ConfigureAwait(false);
        }

        return CellBindingSupport.ToDto(binding, row.ColumnCode, row.MonthNumber, row.SourceEntityId, row.SourceField);
    }

    /// <summary>What the number is worked out by: the fold and the bounds of the window as they are stored.</summary>
    private static (AggregationKind Fold, bool IsStep, CellWindowKind Kind, (int, int, int) From, (int, int, int) To) Rule(CellSourceBinding b)
        => (b.Aggregation, b.IsStep, b.WindowKind, (b.StartMonthOffset, b.StartDay, b.StartHour), (b.EndMonthOffset, b.EndDay, b.EndHour));
}

/// <summary>
/// ✎ D-603: знімає прив'язку (<c>IsActive = 0</c>), не видаляючи: значення PI (<c>ext.CellSourceValue</c>) і позначки
/// ручного значення лишаються історією. Право <c>Integration.Manage</c> і грант <c>Manage</c> на проєкти таблиці.
/// </summary>
public sealed class DeactivateCellBindingHandler(
    ICellSourceBindingStore store,
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    ICellSourceCatalog? cellSources = null)
{
    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "DeactivateCellSourceBinding";

    /// <summary>Знімає прив'язку.</summary>
    /// <param name="id">Прив'язка.</param>
    /// <param name="ct">Скасування.</param>
    public async Task HandleAsync(int id, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct)
            .ConfigureAwait(false);

        var binding = await CellBindingSupport.RequireActiveAsync(store, id, ct).ConfigureAwait(false);
        await ColumnProjectGrants.RequireManageAsync(sources, profile, binding.ColumnDefId, ct).ConfigureAwait(false);

        var row = await store.FindRowAsync(id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Прив'язка {id} зникла між двома читаннями.");
        var old = IntegrationConfigAudit.Snapshot(CellBindingSupport.ToDto(row));

        binding.Deactivate(clock.UtcNow);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await store.SaveAsync(innerCt).ConfigureAwait(false);
            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.CellBindingType, id, AuditOperation,
                old, IntegrationConfigAudit.Snapshot(CellBindingSupport.ToDto(binding, row.ColumnCode, row.MonthNumber, row.SourceEntityId, row.SourceField)),
                IntegrationConfigAudit.Reason("integrationAudit.cellBindingRemoved", ("column", row.ColumnCode), ("row", binding.RowKey)),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // ✎ D-603 (крок 5): знята прив'язка перестає діяти на доступ і зріз одразу.
        await (cellSources?.InvalidateTableAsync(binding.TableDefId, ct) ?? Task.CompletedTask).ConfigureAwait(false);
    }
}
