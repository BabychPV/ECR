// src/Ecr.Application/Templates/Package/Import/TemplateImportRegistryWriter.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Dto;
using Ecr.Application.Registries.Hierarchy;
using Ecr.Domain.Enums;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// Створення й доповнення ДОВІДНИКІВ-залежностей під час імпорту пакета шаблону — тими САМИМИ обробниками, що й ручний
/// шлях (<see cref="CreateRegistryHandler"/>, <see cref="SaveRegistryHierarchyHandler"/>,
/// <see cref="SaveRegistryDefinitionHandler"/>, <see cref="UpsertRegistryEntryHandler"/>, <see cref="SetEntryValidityHandler"/>):
/// ті самі перевірки даних і прав (кожен обробник перевіряє права викликача сам).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Лише ДОДАВАННЯ: наявні поля, рівні, ключі й записи передаються обробнику опису незмінними (ті самі Id і значення),
/// нові — додаються; наявний запис (код без урахування регістру, як <c>UQ_RegistryEntry</c> на колації бази) не
/// чіпається, навіть якщо в пакеті він інший.
/// </para>
/// <para>
/// ⚠ Кличеться в транзакції імпорту (<c>IUnitOfWork.ExecuteInTransactionAsync</c> обробників вкладається в неї): відмова
/// будь-якого кроку відкочує все разом із чернеткою шаблону.
/// </para>
/// <para>
/// ⚠ Обмеження ручного шляху переносяться як є: запис довідника несе код, назву, батька, рівень, значення полів і вікно
/// чинності; порядок (<c>Ordinal</c>), неактивність і одиниця окремого значення ручним обробником запису не задаються —
/// тому й імпортом (звіт про це попереджає).
/// </para>
/// </remarks>
public sealed class TemplateImportRegistryWriter(
    CreateRegistryHandler createRegistry,
    GetRegistryHierarchyHandler readHierarchy,
    SaveRegistryHierarchyHandler hierarchy,
    GetRegistryDefinitionHandler definitions,
    SaveRegistryDefinitionHandler saveDefinition,
    UpsertRegistryEntryHandler upsert,
    SetEntryValidityHandler validity,
    IRegistryStore registries,
    IUnitCatalog units)
{
    /// <summary>Причина зміни опису в журналі.</summary>
    public const string Reason = "Імпорт пакета шаблону";

    /// <summary>Створює відсутні й доповнює наявні довідники з пакета.</summary>
    /// <param name="create">Відсутні довідники, які створити.</param>
    /// <param name="extend">Наявні довідники, які доповнити.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task WriteAsync(
        IReadOnlyList<TemplatePackageRegistryDto> create,
        IReadOnlyList<TemplatePackageRegistryDto> extend,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(extend);
        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);

        // 1. Порожні довідники — щоб поля-посилання будь-якого з них знайшли ціль (зокрема на себе).
        foreach (var registry in create)
        {
            await createRegistry.HandleAsync(registry.Code, registry.NameL10n.Values, registry.IsTemporal, ct).ConfigureAwait(false);
        }

        // 2. Ієрархія й опис: нові — повністю, наявні — наявне незмінним + відсутнє.
        foreach (var registry in create)
        {
            await DefineAsync(registry, catalogue, created: true, ct).ConfigureAwait(false);
        }

        foreach (var registry in extend)
        {
            await DefineAsync(registry, catalogue, created: false, ct).ConfigureAwait(false);
        }

        // 3. Записи: спершу без посилань на інші записи (батьки раніше за дітей), потім значення-посилання.
        var pendingRefs = new List<(TemplatePackageRegistryDto Registry, TemplatePackageRegistryEntryDto Entry, long Id)>();
        foreach (var registry in create.Concat(extend).Where(r => r.EntriesOmitted is null))
        {
            var definition = await registries.FindDefinitionAsync(registry.Code, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Довідник {registry.Code} зник посеред імпорту.");
            var existing = (await registries.FindEntriesByCodesAsync(definition.Id, [.. registry.Entries.Select(e => e.Code)], ct)
                    .ConfigureAwait(false))
                .Select(e => e.Code)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var byCode = registry.Entries.ToDictionary(e => e.Code, StringComparer.OrdinalIgnoreCase);

            foreach (var entry in registry.Entries
                         .Where(e => !existing.Contains(e.Code) && e.IsActive) // неактивні — пропуск (план попереджає)
                         .OrderBy(e => Depth(e, byCode))
                         .ThenBy(e => e.Ordinal)
                         .ThenBy(e => e.Code, StringComparer.Ordinal))
            {
                var parentId = entry.Parent is null
                    ? (long?)null
                    : await EntryIdAsync(registry.Code, entry.Parent, ct).ConfigureAwait(false);
                var result = await upsert.HandleWithWarningsAsync(
                        new RegistryEntryUpsertDto(
                            null, definition.Id, entry.Code, entry.DisplayL10n, parentId,
                            Values(registry, entry, catalogue, refs: null), entry.Level),
                        registry.Code,
                        ct)
                    .ConfigureAwait(false);

                if (entry.ValidFrom is not null || entry.ValidTo is not null)
                {
                    await validity.HandleAsync(registry.Code, result.Id, entry.ValidFrom, entry.ValidTo, ct).ConfigureAwait(false);
                }

                if (entry.Values.Any(v => v.Ref is not null))
                {
                    pendingRefs.Add((registry, entry, result.Id));
                }
            }
        }

        foreach (var (registry, entry, id) in pendingRefs)
        {
            var definition = await registries.FindDefinitionAsync(registry.Code, ct).ConfigureAwait(false);
            var refs = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var value in entry.Values.Where(v => v.Ref is not null))
            {
                refs[value.Field] = await EntryIdAsync(value.Ref!.Registry, value.Ref.Entry, ct).ConfigureAwait(false);
            }

            await upsert.HandleWithWarningsAsync(
                    new RegistryEntryUpsertDto(
                        id, definition!.Id, entry.Code, entry.DisplayL10n,
                        entry.Parent is null ? null : await EntryIdAsync(registry.Code, entry.Parent, ct).ConfigureAwait(false),
                        Values(registry, entry, catalogue, refs), entry.Level),
                    registry.Code,
                    ct)
                .ConfigureAwait(false);
        }
    }

    private async Task DefineAsync(
        TemplatePackageRegistryDto registry, UnitCatalogSnapshot catalogue, bool created, CancellationToken ct)
    {
        var current = await definitions.HandleAsync(registry.Code, ct).ConfigureAwait(false);
        var entity = await registries.FindDefinitionAsync(registry.Code, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Довідника {registry.Code} немає.");

        // Ієрархія: наявні рівні незмінні (той самий порядок), відсутні — у кінці.
        if (registry.IsHierarchical && registry.Levels.Count > 0)
        {
            var have = await readHierarchy.HandleAsync(registry.Code, ct).ConfigureAwait(false);
            var levels = have.Levels
                .Select(l => new RegistryLevelInput(l.Code, l.Name, l.IsOptional, l.AllowsSelfNesting))
                .ToList();
            var known = levels.Select(l => l.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            levels.AddRange(registry.Levels
                .Where(l => !known.Contains(l.Code))
                .OrderBy(l => l.Ordinal)
                .Select(l => new RegistryLevelInput(l.Code, l.NameL10n, l.IsOptional, l.AllowsSelfNesting)));
            if (levels.Count != have.Levels.Count || !have.IsHierarchical)
            {
                await hierarchy.HandleAsync(registry.Code, new SaveRegistryHierarchyRequest(true, levels), ct).ConfigureAwait(false);
            }
        }

        var existingFields = current.Fields.ToDictionary(f => f.Code, StringComparer.OrdinalIgnoreCase);
        var newFields = registry.Fields.Where(f => !existingFields.ContainsKey(f.Code)).ToList();
        var existingKeys = (current.Keys ?? []).Select(k => k.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newKeys = registry.Keys.Where(k => !existingKeys.Contains(k.Code)).ToList();
        var newRules = created ? registry.Rules ?? [] : [];
        if (newFields.Count == 0 && newKeys.Count == 0 && newRules.Count == 0)
        {
            return;
        }

        // ⛔ Наявні поля — ТИМИ САМИМИ значеннями (Id, тип, обов'язковість, ключовість, посилання, одиниця, рівень).
        var fields = current.Fields
            .Select(f =>
            {
                var e = entity.Fields.Single(x => x.Id == f.Id);
                return new RegistryFieldSaveDto(
                    f.Id, f.Code, f.NameL10n, f.DataType, e.Ordinal, e.IsRequired, e.IsKey, f.LookupRegistryDefId, f.UnitId,
                    e.RelationKind, e.OnParentDelete, f.LevelCode);
            })
            .ToList();
        var nextOrdinal = fields.Count == 0 ? 1 : fields.Max(f => f.Ordinal) + 1;
        foreach (var field in newFields.OrderBy(f => f.Ordinal))
        {
            int? lookup = field.RefRegistry is null
                ? null
                : (await registries.FindDefinitionAsync(field.RefRegistry, ct).ConfigureAwait(false))?.Id
                  ?? throw new InvalidOperationException($"Довідника {field.RefRegistry} немає.");
            int? unit = field.Unit is null
                ? null
                : catalogue.Units.TryGetValue(field.Unit, out var u) ? u.Id : throw new InvalidOperationException($"Одиниці {field.Unit} немає.");
            fields.Add(new RegistryFieldSaveDto(
                null, field.Code, field.NameL10n, field.DataType.ToString(), nextOrdinal++, field.IsRequired, field.IsKey,
                lookup, unit, field.RelationKind, field.OnParentDelete, field.Level,
                field.SystemRole is { } role && RegistryFieldRoles.Allowed.ContainsKey(role) ? role : null));
        }

        var keys = (current.Keys ?? [])
            .Select(k => new RegistryKeySaveDto(k.Id, k.Code, k.NameL10n, k.FieldCodes, k.IsPrimary, k.IgnoreCase, k.IsActive))
            .Concat(newKeys.Select(k => new RegistryKeySaveDto(null, k.Code, k.NameL10n, k.Fields, k.IsPrimary, k.IgnoreCase, k.IsActive)))
            .ToList();
        // ⛔ Наявні правила — незмінними; нові — лише для довідника, який імпорт САМ створив (наявному правила не додаються).
        var rules = current.Rules
            .Select(r => new RegistryRuleSaveDto(r.Id, r.Code, r.RuleKind, r.Expression, r.Severity, r.MessageL10n, r.ParametersJson, r.IsActive))
            .Concat(newRules.Select(r => new RegistryRuleSaveDto(
                null, r.Code, r.RuleKind.ToString(), r.Expression, r.Severity.ToString(), r.MessageL10n, r.ParametersJson, r.IsActive)))
            .ToList();

        await saveDefinition.HandleAsync(
                registry.Code,
                new SaveRegistryDefinitionDto(fields, rules, Reason, keys, CodeMode: null),
                ct,
                // Той самий захист від гонки, що й у ручному збереженні: версія щойно прочитаного опису.
                ifMatch: "\"" + current.DefinitionVersion.ToString(CultureInfo.InvariantCulture) + "\"")
            .ConfigureAwait(false);
    }

    private async Task<long> EntryIdAsync(string registryCode, string entryCode, CancellationToken ct)
    {
        var definition = await registries.FindDefinitionAsync(registryCode, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Довідника {registryCode} немає.");
        var entry = (await registries.FindEntriesByCodesAsync(definition.Id, [entryCode], ct).ConfigureAwait(false))
            .FirstOrDefault(e => string.Equals(e.Code, entryCode, StringComparison.OrdinalIgnoreCase) && !e.IsDeleted);
        return entry?.Id ?? throw new InvalidOperationException($"Запису {registryCode}/{entryCode} немає.");
    }

    private static int Depth(TemplatePackageRegistryEntryDto entry, Dictionary<string, TemplatePackageRegistryEntryDto> byCode)
    {
        var depth = 0;
        var current = entry;
        while (current.Parent is not null && byCode.TryGetValue(current.Parent, out var parent) && depth < 64)
        {
            depth++;
            current = parent;
        }

        return depth;
    }

    private static Dictionary<string, object?> Values(
        TemplatePackageRegistryDto registry,
        TemplatePackageRegistryEntryDto entry,
        UnitCatalogSnapshot catalogue,
        Dictionary<string, long>? refs)
    {
        var types = registry.Fields.ToDictionary(f => f.Code, f => f.DataType, StringComparer.Ordinal);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var value in entry.Values)
        {
            if (value.Ref is not null)
            {
                if (refs is not null && refs.TryGetValue(value.Field, out var id))
                {
                    values[value.Field] = id;
                }

                continue;
            }

            var type = types.TryGetValue(value.Field, out var t) ? t : CellDataType.String;
            values[value.Field] = type switch
            {
                CellDataType.Unit => value.Unit is not null && catalogue.Units.TryGetValue(value.Unit, out var u) ? u.Id : null,
                CellDataType.Int or CellDataType.Decimal => value.Numeric is null ? null : decimal.Parse(value.Numeric, CultureInfo.InvariantCulture),
                CellDataType.Bool => value.Bool,
                CellDataType.Date => value.Date,
                _ => value.Text,
            };
        }

        return values;
    }
}
