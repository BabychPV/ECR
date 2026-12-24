// src/Ecr.Application/Templates/Package/Import/TemplateImportPermitWriter.cs
using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Ecr.Application.Permits.Groups;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// Створення й доповнення ТИПІВ і ГРУП дозволів під час імпорту пакета шаблону — тими САМИМИ публічними обробниками, що й ручний
/// шлях (<see cref="CreatePermitTypeHandler"/> → <see cref="ReplacePermitTypeHandler"/> → <see cref="PublishPermitTypeHandler"/>,
/// <see cref="OpenPermitTypeVersionHandler"/>, <see cref="CreatePermitGroupHandler"/>, <see cref="UpdatePermitGroupHandler"/>,
/// <see cref="ReplacePermitGroupTypesHandler"/>): ті самі перевірки складу й прав (кожен обробник перевіряє права викликача сам).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Кличеться в транзакції імпорту: <c>IUnitOfWork.ExecuteInTransactionAsync</c> обробників вкладається в неї, тож відмова
/// будь-якого кроку відкочує й тип, і його реєстри, і чернетку шаблону. Обробники скидають кеші (<c>permitIndex</c>,
/// <c>PermitGroupSnapshotCache</c>) одразу після свого блоку, тобто ДО справжнього коміту; імпорт скидає їх ще раз ПІСЛЯ коміту.
/// </para>
/// <para>
/// ⛔ Доповнення наявного типу — лише ДОДАВАННЯ (<see cref="TemplateImportPermits.Merge"/>): нова версія з опублікованого
/// складу + відсутні таблиці, стовпці, перевірки, значення списків; наявне не змінюється. Наявна група — лише нові типи в кінці
/// складу.
/// </para>
/// </remarks>
public sealed class TemplateImportPermitWriter(
    CreatePermitTypeHandler createType,
    ReplacePermitTypeHandler replaceType,
    PublishPermitTypeHandler publishType,
    OpenPermitTypeVersionHandler openVersion,
    CreatePermitGroupHandler createGroup,
    UpdatePermitGroupHandler updateGroup,
    ReplacePermitGroupTypesHandler replaceGroupTypes,
    IPermitTypeStore permits,
    IPermitGroupStore groups,
    IRegistryStore registries,
    IUnitCatalog units)
{
    /// <summary>Створює й доповнює типи, потім групи (до групи входять лише вже опубліковані типи).</summary>
    /// <param name="package">Пакет.</param>
    /// <param name="createTypes">Відсутні типи, які створити.</param>
    /// <param name="extendTypes">Наявні типи, які доповнити.</param>
    /// <param name="createGroups">Відсутні групи, які створити.</param>
    /// <param name="extendGroups">Наявні групи, які доповнити.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task WriteAsync(
        TemplatePackageDto package,
        IReadOnlyList<TemplatePackagePermitTypeDto> createTypes,
        IReadOnlyList<TemplatePackagePermitTypeDto> extendTypes,
        IReadOnlyList<TemplatePackagePermitGroupDto> createGroups,
        IReadOnlyList<TemplatePackagePermitGroupDto> extendGroups,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (createTypes.Count + extendTypes.Count + createGroups.Count + extendGroups.Count == 0)
        {
            return;
        }

        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);
        int? UnitId(string code) => catalogue.Units.TryGetValue(code, out var unit) ? unit.Id : null;
        var packageRegistries = package.Dependencies.Registries
            .GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var type in createTypes)
        {
            var name = Copy(type.NameL10n.Values);
            var category = PermitTypeCodec.CategoryName(type.Category);
            var created = await createType.HandleAsync(new CreatePermitTypeRequest(type.Code, name, category), ct).ConfigureAwait(false);
            if (type.Status != PermitTypeStatus.Published)
            {
                continue; // ніколи не опублікований тип — лише рядок типу й порожня шапка, як у джерелі
            }

            var content = Content(type, packageRegistries, UnitId);
            var saved = await replaceType.HandleAsync(
                    type.Code, new ReplacePermitTypeRequest(created.RowVersion, name, category, content.Tables, content.Rules, content.HeaderFields), ct)
                .ConfigureAwait(false);
            _ = await publishType.HandleAsync(type.Code, new PublishPermitTypeRequest(TemplateImportPermits.Reason, saved.RowVersion), ct)
                .ConfigureAwait(false);
        }

        foreach (var type in extendTypes)
        {
            var entity = await permits.FindByCodeAsync(type.Code, ct).ConfigureAwait(false)
                         ?? throw new InvalidOperationException($"Тип дозволу {type.Code} зник посеред імпорту.");
            var published = await new PermitTypeReader(registries, permits).ReadPublishedAsync(entity, ct).ConfigureAwait(false);
            var merged = TemplateImportPermits.Merge(
                published, Content(type, packageRegistries, UnitId), await InactiveAsync(entity, ct).ConfigureAwait(false));
            if (merged.Additions.Count == 0)
            {
                continue;
            }

            // Нова версія стартує з опублікованого складу; чернетка = він же + лише додане.
            var opened = await openVersion.HandleAsync(type.Code, ct).ConfigureAwait(false);
            var saved = await replaceType.HandleAsync(
                    type.Code,
                    new ReplacePermitTypeRequest(
                        opened.RowVersion, merged.Content.NameL10n, merged.Content.Category, merged.Content.Tables, merged.Content.Rules,
                        merged.Content.HeaderFields),
                    ct)
                .ConfigureAwait(false);
            _ = await publishType.HandleAsync(type.Code, new PublishPermitTypeRequest(TemplateImportPermits.Reason, saved.RowVersion), ct)
                .ConfigureAwait(false);
        }

        foreach (var group in createGroups)
        {
            var name = Copy(group.NameL10n.Values);
            var description = Copy(group.DescriptionL10n.Values);
            var created = await createGroup.HandleAsync(
                    new CreatePermitGroupRequest(
                        group.Code, name, description, [.. group.Members.OrderBy(m => m.Ordinal).Select(m => m.PermitType)]),
                    ct)
                .ConfigureAwait(false);
            if (!group.IsActive)
            {
                // Ручний шлях створює групу активною; неактивність джерела — тим самим ручним кроком «деактивувати».
                _ = await updateGroup.HandleAsync(group.Code, new UpdatePermitGroupRequest(name, description, false, created.RowVersion), ct)
                    .ConfigureAwait(false);
            }
        }

        foreach (var group in extendGroups)
        {
            var entity = await groups.FindByCodeAsync(group.Code, ct).ConfigureAwait(false)
                         ?? throw new InvalidOperationException($"Групи дозволів {group.Code} немає.");
            var codes = (await permits.ListSummariesAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.Id, t => t.Code);
            var members = entity.Members.OrderBy(m => m.Ordinal).Select(m => codes[m.PermitTypeDefId]).ToList();
            var have = members.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = group.Members.OrderBy(m => m.Ordinal).Select(m => m.PermitType).Where(c => !have.Contains(c)).ToList();
            if (added.Count == 0)
            {
                continue;
            }

            _ = await replaceGroupTypes.HandleAsync(
                    group.Code, new ReplacePermitGroupTypesRequest([.. members, .. added], Convert.ToBase64String(entity.RowVersion)), ct)
                .ConfigureAwait(false);
        }
    }

    private static PermitTypeContent Content(
        TemplatePackagePermitTypeDto type, Dictionary<string, TemplatePackageRegistryDto> registries, Func<string, int?> unitId)
    {
        var problems = new List<string>();
        var content = TemplateImportPermits.Build(type, registries, unitId, problems);

        // План уже відхилив такий тип (incompatible); сюди дійти може лише зміна бази між планом і записом.
        return problems.Count == 0
            ? content
            : throw new InvalidOperationException($"Склад типу дозволу {type.Code} не відновлюється: {string.Join("; ", problems)}");
    }

    /// <summary>Неактивні перевірки й значення списків наявного типу — щоб «додавання» їх не ввімкнуло.</summary>
    private async Task<TemplateImportPermits.Inactive> InactiveAsync(Domain.Entities.Configuration.PermitTypeDef type, CancellationToken ct)
    {
        async Task<IReadOnlySet<string>> RulesAsync(int registryDefId)
            => (await registries.ListRulesAsync(registryDefId, ct).ConfigureAwait(false))
                .Where(r => !r.IsActive).Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var tables = await permits.ListTablesAsync(type.Id, ct).ConfigureAwait(false);
        var tableRules = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        var columns = new Dictionary<int, (string Table, string Column)>();
        foreach (var table in tables)
        {
            tableRules[table.Code] = await RulesAsync(table.RegistryDefId).ConfigureAwait(false);
            if (await registries.FindDefinitionByIdAsync(table.RegistryDefId, ct).ConfigureAwait(false) is { } definition)
            {
                foreach (var field in definition.Fields)
                {
                    columns[field.Id] = (table.Code, field.Code);
                }
            }
        }

        var choices = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in (await permits.ListFieldMetasAsync(type.Id, ct).ConfigureAwait(false))
                     .Where(m => m.ListScope == PermitListScope.TypeOnly && m.ListRegistryDefId is not null))
        {
            if (columns.TryGetValue(meta.RegistryFieldDefId, out var column))
            {
                choices[TemplateImportPermits.Inactive.ListKey(column.Table, column.Column)] =
                    (await registries.ListEntriesAsync(meta.ListRegistryDefId!.Value, ct).ConfigureAwait(false))
                    .Where(e => !e.IsActive && !e.IsDeleted)
                    .Select(e => e.DisplayL10n.Get("en") ?? e.Code)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        return new TemplateImportPermits.Inactive(await RulesAsync(type.HeaderRegistryDefId).ConfigureAwait(false), tableRules, choices);
    }

    private static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string> values)
        => new(values, StringComparer.OrdinalIgnoreCase);
}
