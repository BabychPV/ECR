// src/Ecr.Application/Sources/EntityFieldMapHandlers.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>
/// Заводить мапінг поля джерела на колонку документа або поле реєстру
/// (<c>ext.EntityFieldMap</c>). Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ Прогалина 1 директиви паритету зі старою системою. До цього обробника
/// <see cref="EntityFieldMap"/> заводився лише двома статичними фабриками
/// домену (<see cref="EntityFieldMap.ToColumn"/>,
/// <see cref="EntityFieldMap.ToRegistryField"/>), і обидві викликалися
/// виключно з тестів — жодного шляху АПІ до створення не було. Інженер, що
/// щойно додав нову колонку через <c>SaveColumnDefHandler</c>, не мав способу
/// завести для неї мапінг джерела інакше, ніж ручним SQL. Єдиний наявний
/// обробник над мапінгами — <see cref="PreviewMappingHandler"/> — READ-ONLY.
///
/// ⚠ За зразком <c>SaveColumnDefHandler</c>: право перевіряється першим,
/// існування сутностей-цілей — до запису, а не після (той самий порядок, що в
/// <c>CollectFromSourceHandler</c>).
/// </remarks>
public sealed class CreateEntityFieldMapHandler(
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IUnitCatalog? units = null,
    ICellFillers? fillers = null)
{
    /// <summary>Право на керування інтеграцією (`02-contracts.md` §9).</summary>
    public const string Permission = "Integration.Manage";

    /// <summary>Операція в журналі структурних змін (<c>ФВ-12.10</c>).</summary>
    public const string AuditOperation = "CreateEntityFieldMap";

    /// <summary>Заводить мапінг.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="command">Налаштування мапінгу.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException">
    /// Сутності джерела, колонки, поля реєстру або одиниці немає.
    /// </exception>
    /// <exception cref="BusinessRuleException">
    /// Команда не називає поле джерела, або ціль не відповідає
    /// <see cref="CreateEntityFieldMapCommand.TargetKind"/>.
    /// </exception>
    public async Task<EntityFieldMapDto> HandleAsync(
        int sourceEntityId, CreateEntityFieldMapCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        // ⚠ Той самий «право або 403 permission», що був, — але з профілем:
        // він потрібен для гранта на проєкти цілі (S3).
        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(command.SourceField))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid, "The source field (sourceField) cannot be empty.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.entityFieldMapSourceField" });
        }

        // ⚠ Існування сутності джерела перевіряється ТУТ — так само, як у
        // CollectFromSourceHandler: мапінг на неіснуючу чи вимкнену сутність
        // виглядав би заведеним, а збір за ним не запустився б ніколи.
        var entity = await sources.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {sourceEntityId} немає або вона вимкнена.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                });

        var map = await BuildTargetAsync(profile, sourceEntityId, entity, command, ct).ConfigureAwait(false);

        await ApplyUnitsAsync(map, command, ct).ConfigureAwait(false);

        // ⛔ D-3: перевірка ДО запису, а не спіймане порушення UQ_EntityFieldMap - інакше друга пара
        // (сутність, поле) доїжджала б як збій бази (500). Гонку двох запитів закриває те саме
        // порушення індексу в CollectionStore.AddFieldMapAsync - тією самою відмовою.
        if (await sources.FieldMapExistsAsync(sourceEntityId, map.SourceField, ct).ConfigureAwait(false))
        {
            throw Duplicate(sourceEntityId, map.SourceField);
        }

        if (command.TargetRowKey is not null || command.Aggregation is not null)
        {
            // ⛔ Домен сам відхиляє рядок без агрегації (`ECR-INT-0422`) —
            // тут її НЕ дублюють, а лишень пробрасують обидва значення разом.
            map.SetMaterialization(command.TargetRowKey, command.Aggregation);
        }

        // ФВ-12.10: створення мапінгу лишає слід у журналі структурних змін в одній транзакції із записом.
        EntityFieldMap? created = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            if (map is { TargetColumnDefId: { } filled, TargetRowKey: { } row })
            {
                await CellFillerRefusals.HoldFreeAsync(
                    fillers, [filled], row, static _ => true, innerCt,
                    async (_, c) => await sources.FieldMapExistsAsync(sourceEntityId, map.SourceField, c).ConfigureAwait(false)
                        ? Duplicate(sourceEntityId, map.SourceField)
                        : null).ConfigureAwait(false);
            }

            await EntityFieldMapLifecycle.RequireFieldNotRetiredAsync(sources, map, innerCt).ConfigureAwait(false);

            // A new one for each attempt: after a lost deadlock the transaction runs again, and a mapping saved once already keeps the number of the
            // first attempt, with which it cannot be added a second time.
            created = await sources.AddFieldMapAsync(Copy(map), innerCt).ConfigureAwait(false);

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.FieldMapType, created.Id, AuditOperation,
                oldJson: null, newJson: IntegrationConfigAudit.Snapshot(created),
                reason: IntegrationConfigAudit.Reason("integrationAudit.fieldMapCreated", ("field", created.SourceField), ("entity", sourceEntityId)), innerCt)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return Map(created!);
    }

    /// <summary>The checked mapping as a new one, without a number.</summary>
    private static EntityFieldMap Copy(EntityFieldMap map)
    {
        var copy = map.TargetColumnDefId is { } column
            ? EntityFieldMap.ToColumn(map.SourceEntityId, map.SourceField, column)
            : EntityFieldMap.ToRegistryField(map.SourceEntityId, map.SourceField, map.TargetRegistryFieldDefId!.Value);
        copy.SetUnits(map.SourceUnitId, map.TargetUnitId);
        copy.SetMaterialization(map.TargetRowKey, map.Aggregation);
        return copy;
    }

    /// <summary>Ключ каталогу відмови «пара (сутність, поле) уже має мапінг».</summary>
    public const string DuplicateKey = "err.ECR-INT-0409.fieldMapDuplicate";

    /// <summary>
    /// Відмова «мапінг цієї пари вже є» - <c>409 ECR-INT-0409</c> (конфлікт стану: треба змінити наявний
    /// мапінг, а не заводити другий).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="sourceField">Поле в джерелі.</param>
    public static BusinessRuleException Duplicate(int sourceEntityId, string sourceField)
        => new(
            ErrorCodes.EntityFieldMapStateConflict,
            $"Для сутності джерела {sourceEntityId} мапінг поля «{sourceField}» уже є: змініть його, а не заводьте другий.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = DuplicateKey,
                ["sourceField"] = sourceField,
                ["sourceEntityId"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Будує мапінг на потрібний вид цілі, перевіривши, що вона існує.</summary>
    private async Task<EntityFieldMap> BuildTargetAsync(
        AccessProfile profile, int sourceEntityId, SourceEntity entity, CreateEntityFieldMapCommand command,
        CancellationToken ct)
    {
        switch (command.TargetKind)
        {
            case FieldTargetKind.Column:
                if (command.TargetRegistryFieldDefId is not null)
                {
                    throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        "Мапінг на колонку (targetKind=Column) не приймає targetRegistryFieldDefId.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REQ-0422.entityFieldMapColumnExtraField",
                        });
                }

                var columnDefId = command.TargetColumnDefId
                    ?? throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        "Мапінг на колонку (targetKind=Column) вимагає targetColumnDefId.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REQ-0422.entityFieldMapColumnRequired",
                        });

                if (!await sources.ColumnDefExistsAsync(columnDefId, ct).ConfigureAwait(false))
                {
                    throw new NotFoundException(
                        ErrorCodes.EntityFieldMapTargetNotFound,
                        $"Колонки {columnDefId} немає, або її видалено.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-INT-0405.column",
                            ["columnDefId"] = columnDefId.ToString(CultureInfo.InvariantCulture),
                        });
                }

                await ColumnProjectGrants.RequireManageAsync(sources, profile, columnDefId, ct).ConfigureAwait(false);

                return EntityFieldMap.ToColumn(sourceEntityId, command.SourceField, columnDefId);

            case FieldTargetKind.RegistryField:
                if (command.TargetColumnDefId is not null)
                {
                    throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        "Мапінг на поле реєстру (targetKind=RegistryField) не приймає targetColumnDefId.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REQ-0422.entityFieldMapRegistryFieldExtraColumn",
                        });
                }

                var registryFieldDefId = command.TargetRegistryFieldDefId
                    ?? throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        "Мапінг на поле реєстру (targetKind=RegistryField) вимагає targetRegistryFieldDefId.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REQ-0422.entityFieldMapRegistryFieldRequired",
                        });

                // ⛔ ФВ-8.11: рядок-адресат і згортка адресують РЯДОК ТАБЛИЦІ
                // документа; у поля довідника рядка немає. Прийняти їх мовчки
                // означало б мапінг, який виглядає матеріалізованим, а
                // матеріалізувати його нікуди.
                if (command.TargetRowKey is not null || command.Aggregation is not null)
                {
                    throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        "Мапінг на поле реєстру не приймає targetRowKey і aggregation.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REQ-0422.entityFieldMapRegistryFieldMaterialization",
                        });
                }

                var owner = await sources.FindRegistryFieldOwnerAsync(registryFieldDefId, ct).ConfigureAwait(false)
                    ?? throw new NotFoundException(
                        ErrorCodes.EntityFieldMapTargetNotFound,
                        $"Поля реєстру {registryFieldDefId} немає.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-INT-0405.registryField",
                            ["registryFieldDefId"] = registryFieldDefId.ToString(CultureInfo.InvariantCulture),
                        });

                // ⛔ ФВ-8.11: сутність наповнює РІВНО той довідник, до якого
                // прив'язана. Поле сусіднього довідника (або будь-яке поле, поки
                // сутність не прив'язана) — це синхронізація, що пише в чужі записи.
                if (entity.RegistryDefId != owner)
                {
                    throw new BusinessRuleException(
                        ErrorCodes.RequestInvalid,
                        entity.RegistryDefId is null
                            ? $"Сутність джерела {sourceEntityId} не прив'язана до довідника."
                            : $"Поле реєстру {registryFieldDefId} належить іншому довіднику, ніж прив'язаний до сутності {sourceEntityId}.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = entity.RegistryDefId is null
                                ? "err.ECR-REQ-0422.entityFieldMapRegistryNotBound"
                                : "err.ECR-REQ-0422.entityFieldMapRegistryFieldForeign",
                            ["sourceEntityId"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                            ["registryFieldDefId"] = registryFieldDefId.ToString(CultureInfo.InvariantCulture),
                        });
                }

                // ⛔ L4-07 (D-202): мапінг на поле довідника — це запис збором у ЦЕЙ довідник; Integration.Manage
                // без права на дані довідника (Registry.EditData / грант Write; заборона = 404) його не заводить.
                await Registries.RegistryAccess
                    .RequireAsync(access, currentUser, Registries.UpsertRegistryEntryHandler.Permission, Ecr.Domain.Enums.GrantLevel.Write, owner, ct)
                    .ConfigureAwait(false);

                return EntityFieldMap.ToRegistryField(sourceEntityId, command.SourceField, registryFieldDefId);

            default:
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid, $"Unknown mapping target kind: {command.TargetKind}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REQ-0422.entityFieldMapTargetKindUnknown",
                        ["targetKind"] = command.TargetKind.ToString(),
                    });
        }
    }

    /// <summary>Ключ каталогу відмови «цільова одиниця мапінгу — не одиниця колонки».</summary>
    public const string TargetNotColumnUnitKey = "err.ECR-REQ-0422.fieldMapTargetNotColumnUnit";

    /// <summary>The same refusal when the unit stands on the row.</summary>
    public const string TargetNotRowUnitKey = "err.ECR-REQ-0422.fieldMapTargetNotRowUnit";

    /// <summary>Перевіряє й ставить одиниці межі інтеграції (ФВ-16.9).</summary>
    /// <remarks>
    /// ⛔ F1-02 (аудит 9): форма конфігуратора (<c>CreateMappingModal</c>) одиниць не шле, і мапінг у
    /// колонку з одиницею (<c>ColumnDef.UnitId</c>, ФВ-16.1) лишався без них: значення з PI лягало
    /// «як є» під чужою одиницею (<c>Sm3/d</c> у колонку <c>Sm3/h</c> — ×24), а зміна UOM атрибута
    /// в PI не ставила збір на паузу (<c>IsDeclaredUnit(null, …)</c> = «нема з чим порівняти»).
    /// Тепер для колонки з одиницею:
    /// <list type="bullet">
    /// <item>ціль — одиниця колонки; інша явна ціль — відмова (комірка зберігає значення в одиниці
    /// колонки, і число в іншій одиниці там хибне);</item>
    /// <item>джерело, якщо його не названо, — теж одиниця колонки. Це ОГОЛОШЕННЯ, яке перший же збір
    /// звіряє з UOM атрибута (ФВ-16.9): інша одиниця в PI — пауза мапінгу з фактичною одиницею, яку
    /// адміністратор приймає (<c>accept-unit-change</c>), і далі конверсія на межі (ФВ-16.10). Тиха
    /// помилка стає видимою паузою, а форма лишається простою.</item>
    /// </list>
    /// A column without a unit in a row that has one: the unit of the row is the unit of the cell, and the same rules hold.
    /// Neither has a unit, or the target is a registry field: as before.
    /// </remarks>
    private async Task ApplyUnitsAsync(EntityFieldMap map, CreateEntityFieldMapCommand command, CancellationToken ct)
    {
        var sourceUnit = command.SourceUnitId;
        var targetUnit = command.TargetUnitId;

        var (cellUnit, ofRow) = await CellUnitAsync(map.TargetColumnDefId, command.TargetRowKey, ct).ConfigureAwait(false);
        if (cellUnit is { } cellUnitId)
        {
            if (targetUnit is { } explicitTarget && explicitTarget != cellUnitId && ofRow)
            {
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    $"The target unit of the mapping must be the unit of the row \"{command.TargetRowKey}\": the cell stores its value in it.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = TargetNotRowUnitKey,
                        ["rowKey"] = command.TargetRowKey,
                        ["unit"] = await sources.FindUnitCodeAsync(cellUnitId, ct).ConfigureAwait(false),
                    });
            }

            if (targetUnit is { } explicitUnit && explicitUnit != cellUnitId)
            {
                throw new BusinessRuleException(
                    ErrorCodes.RequestInvalid,
                    "Цільова одиниця мапінгу мусить бути одиницею колонки: комірка зберігає значення саме в ній.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = TargetNotColumnUnitKey,
                        ["targetUnitId"] = explicitUnit.ToString(CultureInfo.InvariantCulture),
                        ["columnUnitId"] = cellUnitId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            targetUnit = cellUnitId;
            sourceUnit ??= cellUnitId;
        }

        if (sourceUnit is null && targetUnit is null)
        {
            // ⛔ Z2-04: інтеграл без жодної одиниці нічне перенесення відхиляє на кожному періоді
            // (`integralUnitsUndeclared`) - відмова тут, а не після першого прогону.
            if (command.Aggregation == AggregationKind.TimeIntegral)
            {
                await FieldMapUnitCompatibility
                    .EnsureAsync(units, command.SourceField, null, null, command.Aggregation, ct)
                    .ConfigureAwait(false);
            }

            return;
        }

        if (sourceUnit is { } sourceUnitId
            && !await sources.UnitExistsAsync(sourceUnitId, ct).ConfigureAwait(false))
        {
            throw new NotFoundException(
                ErrorCodes.UnitNotFound, $"Unit {sourceUnitId} is not in the registry.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-UOM-0404.unitId",
                    ["id"] = sourceUnitId.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (targetUnit is { } targetUnitId
            && !await sources.UnitExistsAsync(targetUnitId, ct).ConfigureAwait(false))
        {
            throw new NotFoundException(
                ErrorCodes.UnitNotFound, $"Unit {targetUnitId} is not in the registry.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-UOM-0404.unitId",
                    ["id"] = targetUnitId.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ⛔ D-4: одиниці різної розмірності (MJ -> kg) - відмова зараз, а не мапінг, що мовчить.
        await FieldMapUnitCompatibility
            .EnsureAsync(units, command.SourceField, sourceUnit, targetUnit, command.Aggregation, ct)
            .ConfigureAwait(false);

        map.SetUnits(sourceUnit, targetUnit);
    }

    /// <summary>The unit in which the cell holds its number: of the column, and without it of the row.</summary>
    private async Task<(int? UnitId, bool OfRow)> CellUnitAsync(int? columnDefId, string? rowKey, CancellationToken ct)
    {
        if (columnDefId is not { } column)
        {
            return (null, false);
        }

        if (await sources.FindColumnUnitIdAsync(column, ct).ConfigureAwait(false) is { } ofColumn)
        {
            return (ofColumn, false);
        }

        return rowKey is null ? (null, false) : (await sources.FindRowUnitIdAsync(column, rowKey, ct).ConfigureAwait(false), true);
    }

    /// <summary>Складає DTO мапінгу для відповіді.</summary>
    private static EntityFieldMapDto Map(EntityFieldMap map) => EntityFieldMapLifecycle.Map(map);
}

/// <summary>Налаштування нового мапінгу, що приходять із форми конфігуратора.</summary>
/// <param name="SourceField">Поле або тег у джерелі.</param>
/// <param name="TargetKind">Куди лягає значення: колонка чи поле реєстру.</param>
/// <param name="TargetColumnDefId">Колонка-ціль; обов'язкове для <see cref="FieldTargetKind.Column"/>.</param>
/// <param name="TargetRegistryFieldDefId">
/// Поле реєстру-ціль; обов'язкове для <see cref="FieldTargetKind.RegistryField"/>.
/// </param>
/// <param name="SourceUnitId">Одиниця ДЖЕРЕЛА (ФВ-16.9); <c>null</c> — безрозмірне.</param>
/// <param name="TargetUnitId">Одиниця, у якій значення лягає в ECR; <c>null</c> — безрозмірне.</param>
/// <param name="TargetRowKey">
/// Рядок-адресат (<c>D-118</c>); <c>null</c> — мапінг не матеріалізується, точки
/// лишаються сирими для звірки.
/// </param>
/// <param name="Aggregation">Спосіб згортання точок періоду; обов'язковий разом із <paramref name="TargetRowKey"/>.</param>
public sealed record CreateEntityFieldMapCommand(
    string SourceField,
    FieldTargetKind TargetKind,
    int? TargetColumnDefId,
    int? TargetRegistryFieldDefId,
    int? SourceUnitId,
    int? TargetUnitId,
    string? TargetRowKey,
    AggregationKind? Aggregation);

/// <summary>Мапінг у відповіді на створення.</summary>
/// <param name="Id">Ідентифікатор запису <c>ext.EntityFieldMap</c>.</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourceField">Поле в джерелі.</param>
/// <param name="TargetKind">Куди лягає значення.</param>
/// <param name="TargetColumnDefId">Колонка-ціль; <c>null</c> — мапінг на поле реєстру.</param>
/// <param name="TargetRegistryFieldDefId">Поле реєстру-ціль; <c>null</c> — мапінг на колонку.</param>
/// <param name="SourceUnitId">Одиниця джерела; <c>null</c> — безрозмірне.</param>
/// <param name="TargetUnitId">Одиниця цілі; <c>null</c> — безрозмірне.</param>
/// <param name="TargetRowKey">Рядок-адресат; <c>null</c> — не матеріалізується.</param>
/// <param name="Aggregation">Спосіб згортання точок періоду.</param>
/// <param name="IsActive">Чи діє мапінг.</param>
/// <param name="PendingSourceUnitChange">
/// Збір помітив іншу одиницю джерела і поставив мапінг на паузу; <c>null</c> — ні (ФВ-16.9).
/// </param>
public sealed record EntityFieldMapDto(
    int Id,
    int SourceEntityId,
    string SourceField,
    FieldTargetKind TargetKind,
    int? TargetColumnDefId,
    int? TargetRegistryFieldDefId,
    int? SourceUnitId,
    int? TargetUnitId,
    string? TargetRowKey,
    AggregationKind? Aggregation,
    bool IsActive,
    PendingSourceUnitChange? PendingSourceUnitChange);

/// <summary>Зміна одиниці джерела, що чекає рішення людини (ФВ-16.9).</summary>
/// <param name="ActualUnitCode">Одиниця, яку віддає джерело.</param>
/// <param name="ActualUnitId">Її id у довіднику; <c>null</c> — її спершу треба завести.</param>
/// <param name="DetectedAt">Коли збір це помітив.</param>
public sealed record PendingSourceUnitChange(string ActualUnitCode, int? ActualUnitId, DateTime DetectedAt)
{
    /// <summary>Позначка мапінгу; <c>null</c> — рішення не чекається.</summary>
    /// <param name="code">Код одиниці з позначки.</param>
    /// <param name="unitId">Id одиниці з позначки.</param>
    /// <param name="detectedAt">Час позначки.</param>
    public static PendingSourceUnitChange? From(string? code, int? unitId, DateTime? detectedAt)
        => code is null || detectedAt is not { } at ? null : new(code, unitId, at);
}
