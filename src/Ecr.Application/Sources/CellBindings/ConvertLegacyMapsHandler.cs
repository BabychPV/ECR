// src/Ecr.Application/Sources/CellBindings/ConvertLegacyMapsHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Sources.CellBindings;

/// <summary>
/// ✎ D-603 крок 10: «Перевести на прив'язку» — кожен мапінг поля на одну комірку (<c>ext.EntityFieldMap</c> з
/// <c>TargetRowKey</c>) у межах сутності, таблиці або версії шаблону стає прив'язкою цієї комірки
/// (<c>ext.CellSourceBinding</c>) з тим самим якорем збору, тією самою згорткою й календарним місяцем — рівно тим, що
/// робив legacy-синк (<c>Period.FoldBounds</c> делегує в <c>CellWindowRule</c> календарним місяцем). Пробний запуск
/// показує підсумок кожного мапінгу; застосування — одна транзакція. Право <c>Integration.Manage</c> і грант
/// <c>Manage</c> на проєкти кожної таблиці.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Мапінг НЕ видаляється і НЕ ставиться на паузу: він — якір збору прив'язки й пояснення вже зібраних точок
/// (<c>BE-27</c>). Знімається лише його адресат (<c>SetMaterialization(null, null)</c> — «сирий» мапінг, легальний за
/// <c>D-118</c>), тож legacy-синк більше не пише в комірку, а прив'язка пише. Старий і новий стан мапінгу — у журналі
/// структурних змін тією самою транзакцією; кожна прив'язка — свій запис.
/// </para>
/// <para>
/// ⛔ Значення комірок НЕ змінюються. Legacy-синк не перезаписував комірку, остання зміна якої — людська; прив'язка
/// судить лише позначку ручного значення (<c>D-603</c>), тож кожна така комірка з непорожнім значенням отримує позначку
/// «ручне значення замість PI» з системною причиною (<c>D-603</c>, відповідь 2) — у тій самій транзакції. Перерахунку
/// немає: жодне число не змінилося. Наступний синк пише в решту комірок лише те, що відрізняється від їхнього значення
/// (той самий фолд — те саме число, запису немає).
/// </para>
/// <para>
/// ⚠ Повтор ідемпотентний: переведений мапінг уже «сирий», тож у межі не потрапляє — повторний пробний запуск
/// порожній, повторне застосування нічого не пише.
/// </para>
/// <para>
/// ⛔ Відмови — по мапінгу, з ключем каталогу (пробний запуск і застосування однаково; застосування переводить ті, що
/// пройшли): немає гранта <c>Manage</c> на проєкти таблиці; ціль видалена; згортка невідома; колонка — формула / не
/// місячна / не числова; таблиця Q-17; рядка немає у фіксованій таблиці; ту саму комірку адресують кілька мапінгів;
/// комірку вже займає прив'язка; екземпляри періодів «до X» на таблиці іншої версії (B2, ще не закриті).
/// </para>
/// </remarks>
public sealed class ConvertLegacyMapsHandler(
    IFieldMapConversionStore store,
    ICellSourceBindingStore bindings,
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IMonthColumnRouter monthRouter,
    ICellSourceCatalog? cellSources = null)
{
    /// <summary>Операція журналу структурних змін над мапінгом.</summary>
    public const string FieldMapAuditOperation = "ConvertFieldMapToCellBinding";

    /// <summary>Системна причина позначки ручного значення на комірці людини (видна в підказці сітки).</summary>
    public const string ManualReason = "Kept on conversion from field mapping to PI binding";

    /// <summary>Найбільше мапінгів, які можна назвати в <c>fieldMapIds</c>.</summary>
    public const int MaxFieldMapIds = IFieldMapConversionStore.MaxCandidates;

    /// <summary>Показує або виконує перевод.</summary>
    /// <param name="command">Межі, вибрані мапінги, пробний запуск.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<ConvertLegacyMapsResult> HandleAsync(ConvertLegacyMapsCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, SaveDataSourceHandler.Permission, ct)
            .ConfigureAwait(false);

        var scopes = (command.SourceEntityId is null ? 0 : 1) + (command.TableDefId is null ? 0 : 1)
                     + (command.TemplateVersionId is null ? 0 : 1);
        var picked = command.FieldMapIds ?? [];
        if (scopes != 1 || picked.Count > MaxFieldMapIds || picked.Distinct().Count() != picked.Count)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Перевод потребує рівно одних меж (сутність, таблиця або версія шаблону) і різних мапінгів у fieldMapIds.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.legacyConversionScope",
                    ["max"] = MaxFieldMapIds,
                });
        }

        await RequireScopeAsync(command, ct).ConfigureAwait(false);

        var candidates = await store
            .FindCandidatesAsync(new FieldMapConversionScope(command.SourceEntityId, command.TableDefId, command.TemplateVersionId), ct)
            .ConfigureAwait(false);
        if (candidates.Count > IFieldMapConversionStore.MaxCandidates)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"У межах понад {IFieldMapConversionStore.MaxCandidates} мапінгів: переводьте частинами (таблиця, сутність).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.legacyConversionTooMany",
                    ["max"] = IFieldMapConversionStore.MaxCandidates,
                });
        }

        if (picked.Count > 0)
        {
            var only = picked.ToHashSet();
            candidates = [.. candidates.Where(c => only.Contains(c.Map.Id))];
        }

        var plan = await PlanAsync(candidates, profile, ct).ConfigureAwait(false);

        var passing = plan.Where(p => p.Refusal is null).ToList();
        var manual = passing.Count == 0
            ? new Dictionary<(int ColumnDefId, string RowKey), int>()
            : await store.CountHumanCellsAsync(
                    [.. passing.Select(p => new ConvertedCellTarget(0, p.Candidate.Table.Id, p.Candidate.Column.Id, p.RowKey))],
                    ct)
                .ConfigureAwait(false);

        if (command.DryRun || passing.Count == 0)
        {
            return Result(command.DryRun, plan, manual, created: null, kept: null);
        }

        var userId = EntityFieldMapLifecycle.RequireUserId(currentUser);
        var now = clock.UtcNow;
        var created = new Dictionary<int, CellSourceBinding>();
        IReadOnlyDictionary<int, int> kept = new Dictionary<int, int>();

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // (1) Адресат мапінгу знято — legacy-синк більше не пише в комірку. Мапінг перечитано з відстеженням: між
            // планом і записом його могли змінити, і тоді перевод — 409, а не прив'язка за застарілим планом.
            var before = new Dictionary<int, string>();
            var maps = new Dictionary<int, EntityFieldMap>();
            foreach (var step in passing)
            {
                var planned = step.Candidate.Map;
                var map = await sources.FindFieldMapAsync(planned.Id, innerCt).ConfigureAwait(false);
                if (map is null
                    || map.TargetRowKey != step.RowKey
                    || map.TargetColumnDefId != planned.TargetColumnDefId
                    || map.Aggregation != step.Aggregation)
                {
                    throw new ConcurrencyConflictException(
                        ErrorCodes.EntityFieldMapStateConflict,
                        $"Мапінг {planned.Id} змінили після пробного запуску переводу.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-INT-0409.legacyMapChanged",
                            ["fieldMapId"] = planned.Id.ToString(CultureInfo.InvariantCulture),
                        });
                }

                before[map.Id] = IntegrationConfigAudit.Snapshot(map);
                map.SetMaterialization(null, null);
                maps[map.Id] = map;
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // (2) Прив'язки: той самий якір, та сама згортка й форма ряду, календарний місяць; ручне значення дозволене
            // (D-603, відповідь 3) — інакше позначки людських значень нижче не мали б сили.
            var fresh = passing.Select(p => CellSourceBinding.Create(
                    p.Candidate.Map.Id, p.Candidate.Table.Id, p.Candidate.Column.Id, p.RowKey,
                    p.Aggregation!.Value, p.Candidate.Map.IsStep, CellWindowSpec.CalendarMonth,
                    allowManualOverride: true, userId, now))
                .ToList();
            await bindings.AddRangeAsync(fresh, innerCt).ConfigureAwait(false);
            for (var i = 0; i < passing.Count; i++)
            {
                created[passing[i].Candidate.Map.Id] = fresh[i];
            }

            // (3) Значення людини лишаються ручними (значення комірок не змінюються).
            kept = await store.KeepHumanCellsAsManualAsync(
                    [.. passing.Select((p, i) => new ConvertedCellTarget(
                        fresh[i].Id, p.Candidate.Table.Id, p.Candidate.Column.Id, p.RowKey))],
                    ManualReason, userId, now, innerCt)
                .ConfigureAwait(false);

            // (4) Журнал: мапінг (старий → новий стан) і кожна прив'язка.
            foreach (var step in passing)
            {
                var candidate = step.Candidate;
                var map = maps[candidate.Map.Id];
                var rowKey = step.RowKey;
                await IntegrationConfigAudit.WriteAsync(
                    audit, clock, currentUser, IntegrationConfigAudit.FieldMapType, map.Id, FieldMapAuditOperation,
                    before[map.Id], IntegrationConfigAudit.Snapshot(map),
                    IntegrationConfigAudit.Reason(
                        "integrationAudit.fieldMapConvertedToBinding",
                        ("field", map.SourceField), ("column", candidate.Column.Code), ("row", rowKey)),
                    innerCt).ConfigureAwait(false);

                var binding = created[map.Id];
                var dto = CellBindingSupport.ToDto(
                    binding, candidate.Column.Code, candidate.Column.MonthNumber, map.SourceEntityId, map.SourceField);
                await IntegrationConfigAudit.WriteAsync(
                    audit, clock, currentUser, IntegrationConfigAudit.CellBindingType, binding.Id,
                    CreateCellBindingsHandler.AuditOperation, oldJson: null, newJson: IntegrationConfigAudit.Snapshot(dto),
                    IntegrationConfigAudit.Reason(
                        "integrationAudit.cellBindingConverted",
                        ("column", candidate.Column.Code), ("row", rowKey), ("field", map.SourceField)),
                    innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        // Нові прив'язки діють на доступ і зріз одразу (як після «Прив'язати до PI…»).
        if (cellSources is not null)
        {
            foreach (var tableDefId in passing.Select(p => p.Candidate.Table.Id).Distinct())
            {
                await cellSources.InvalidateTableAsync(tableDefId, ct).ConfigureAwait(false);
            }
        }

        return Result(dryRun: false, plan, manual, created, kept);
    }

    /// <summary>Межі існують: сутність (будь-якого стану), таблиця, версія шаблону — інакше 404.</summary>
    private async Task RequireScopeAsync(ConvertLegacyMapsCommand command, CancellationToken ct)
    {
        if (command.SourceEntityId is { } entityId
            && await sources.FindSourceEntityAnyStateAsync(entityId, ct).ConfigureAwait(false) is null)
        {
            throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {entityId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = entityId.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (command.TableDefId is { } tableDefId)
        {
            await CellBindingSupport.RequireTableAsync(bindings, tableDefId, ct).ConfigureAwait(false);
        }

        if (command.TemplateVersionId is { } versionId
            && !await store.TemplateVersionExistsAsync(versionId, ct).ConfigureAwait(false))
        {
            throw new NotFoundException(
                ErrorCodes.EntityFieldMapTargetNotFound,
                $"Версії шаблону {versionId} немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0405.templateVersion",
                    ["templateVersionId"] = versionId.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>Рішення про кожен мапінг; перша відмова — його підсумок.</summary>
    private async Task<List<PlanStep>> PlanAsync(
        IReadOnlyList<FieldMapConversionCandidate> candidates, AccessProfile profile, CancellationToken ct)
    {
        // Грант — на проєкти таблиці (колонки однієї таблиці — ті самі проєкти): одна перевірка на таблицю.
        var grants = new Dictionary<int, EcrException?>();
        foreach (var candidate in candidates)
        {
            if (grants.ContainsKey(candidate.Table.Id))
            {
                continue;
            }

            try
            {
                await ColumnProjectGrants.RequireManageAsync(sources, profile, candidate.Column.Id, ct).ConfigureAwait(false);
                grants[candidate.Table.Id] = null;
            }
            catch (AccessDeniedException denied)
            {
                grants[candidate.Table.Id] = denied;
            }
        }

        var reachable = candidates.Where(c => grants[c.Table.Id] is null).Select(c => c.Table.Id).Distinct().ToList();
        var split = reachable.Count == 0
            ? new HashSet<int>()
            : await store.VersionSplitTablesAsync(reachable, ct).ConfigureAwait(false);

        // Ключ рядка й згортка — знімок ДО запису: запис знімає адресат мапінгу.
        return [.. candidates.Select(c => new PlanStep(
            c, grants[c.Table.Id] ?? Refusal(c, split), c.Map.TargetRowKey!, c.Map.Aggregation))];
    }

    /// <summary>Перша відмова мапінгу в порядку, у якому людина виправляла б причину.</summary>
    private BusinessRuleException? Refusal(FieldMapConversionCandidate candidate, IReadOnlySet<int> split)
    {
        var column = candidate.Column;
        var table = candidate.Table;
        var rowKey = candidate.Map.TargetRowKey!;

        if (column.IsDeleted || table.IsDeleted || candidate.SheetDeleted)
        {
            return new BusinessRuleException(
                ErrorCodes.EntityFieldMapStateConflict,
                $"Колонку «{column.Code}» мапінгу видалено зі структури шаблону: переводити нікуди.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.legacyMapTargetDeleted",
                    ["column"] = column.Code,
                    ["rowKey"] = rowKey,
                });
        }

        if (candidate.Map.Aggregation is null)
        {
            return new BusinessRuleException(
                ErrorCodes.SourceUnitChanged,
                $"Перетворення «{candidate.Map.TransformCode}» мапінгу не є згорткою прив'язки: відповідника немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.legacyAggregationUnsupported",
                    ["transform"] = candidate.Map.TransformCode ?? string.Empty,
                    ["column"] = column.Code,
                });
        }

        if (CellBindingSupport.BindableColumnRefusal(column) is { } columnRefusal)
        {
            return columnRefusal;
        }

        if (monthRouter is { Enabled: true } && monthRouter.AppliesToTable(table))
        {
            return new BusinessRuleException(
                ErrorCodes.EntityFieldMapStateConflict,
                $"Таблиця «{table.Code}» маршрутизує місяці (Q-17): прив'язка комірок до PI тут поки не підтримується.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.bindingRoutedTable",
                    ["table"] = table.Code,
                });
        }

        if (table.RowMode == TableRowMode.Fixed && !candidate.TemplateRowExists)
        {
            return new BusinessRuleException(
                ErrorCodes.SourceUnitChanged,
                $"Рядка «{rowKey}» немає в шаблоні таблиці.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0422.bindingRowNotFound",
                    ["rowKey"] = rowKey,
                });
        }

        if (candidate.SharedCount > 1)
        {
            // Legacy писав у таку комірку кожним мапінгом (перемагав останній запис) — у прив'язки один тег на комірку,
            // і вибирати тег за людину перевод не має права.
            return new BusinessRuleException(
                ErrorCodes.EntityFieldMapStateConflict,
                $"Комірку «{column.Code}» рядка «{rowKey}» наповнюють {candidate.SharedCount} мапінги: лишіть один.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.legacyMapCellShared",
                    ["column"] = column.Code,
                    ["rowKey"] = rowKey,
                    ["maps"] = candidate.SharedCount,
                });
        }

        if (candidate.CellTaken)
        {
            return CreateCellBindingsHandler.CellTaken(column.Code, rowKey);
        }

        if (split.Contains(table.Id))
        {
            return new BusinessRuleException(
                ErrorCodes.EntityFieldMapStateConflict,
                $"Частина періодів таблиці «{table.Code}» живе на іншій версії шаблону (перенос «з місяця»): прив'язка туди не писала б.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0409.legacyMapVersionSplit",
                    ["table"] = table.Code,
                });
        }

        return null;
    }

    private static ConvertLegacyMapsResult Result(
        bool dryRun,
        List<PlanStep> plan,
        IReadOnlyDictionary<(int ColumnDefId, string RowKey), int> manual,
        Dictionary<int, CellSourceBinding>? created,
        IReadOnlyDictionary<int, int>? kept)
    {
        var rows = plan.Select(step =>
        {
            var c = step.Candidate;
            var rowKey = step.RowKey;
            var details = step.Refusal?.Details ?? new Dictionary<string, object?>();
            var binding = created?.GetValueOrDefault(c.Map.Id);
            var manualCells = step.Refusal is not null
                ? 0
                : binding is not null && kept is not null
                    ? kept.GetValueOrDefault(binding.Id)
                    : manual.GetValueOrDefault((c.Column.Id, rowKey));

            return new FieldMapConversionRowDto(
                c.Map.Id,
                c.Map.SourceEntityId,
                c.Map.SourceField,
                c.Map.IsActive,
                c.Table.Id,
                c.Table.Code,
                c.Column.Id,
                c.Column.Code,
                c.Column.IsMonthColumn ? c.Column.MonthNumber : null,
                rowKey,
                step.Aggregation,
                c.Map.IsStep,
                Ok: step.Refusal is null,
                step.Refusal?.ErrorCode,
                details.GetValueOrDefault("messageKey") as string,
                step.Refusal is null
                    ? null
                    : details
                        .Where(d => d.Key != "messageKey" && d.Value is not null)
                        .ToDictionary(
                            d => d.Key,
                            d => Convert.ToString(d.Value, CultureInfo.InvariantCulture) ?? string.Empty,
                            StringComparer.Ordinal),
                manualCells,
                binding?.Id);
        }).ToList();

        return new ConvertLegacyMapsResult(
            dryRun,
            Convertible: rows.Count(r => r.Ok),
            Converted: created?.Count ?? 0,
            ManualCellsKept: rows.Where(r => r.Ok).Sum(r => r.ManualCells),
            rows);
    }

    /// <summary>Кандидат, його відмова (<c>null</c> — переводиться), ключ рядка й згортка на мить плану.</summary>
    private sealed record PlanStep(FieldMapConversionCandidate Candidate, EcrException? Refusal, string RowKey, AggregationKind? Aggregation);
}
