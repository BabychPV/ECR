// src/Ecr.Application/Templates/Package/Import/ImportTemplatePackageHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// <c>POST /api/v1/templates/import</c>: план (<c>dryRun=true</c>) і запис (<c>dryRun=false</c>) пакета
/// <c>ecr-template-package</c> v1 (DESIGN-TEMPLATE-PACKAGE-2026-12-02 §4). Право <c>Template.Import</c>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Порядок: право → межі пакета → стан бази → план → (запис) хеш плану → блокери → залежності → одна транзакція
/// (чернетка + подія журналу) → ПІСЛЯ коміту: інвалідація кешу й перевірки публікації по чернетці.
/// </para>
/// <para>
/// ⛔ Залежності за згодою пише ручний шлях, в ОДНІЙ транзакції з чернеткою: довідники (<see cref="TemplateImportRegistryWriter"/>),
/// потім типи й групи дозволів (<see cref="TemplateImportPermitWriter"/>) — їхні реєстри створює публікація типу чи створення групи,
/// а не запис довідників. Кеші типів і груп дозволів скидаються ПІСЛЯ коміту.
/// </para>
/// </remarks>
public sealed class ImportTemplatePackageHandler(
    ITemplateImportStateReader state,
    ITemplatePackageDraftWriter writer,
    TemplateImportRegistryWriter registryWriter,
    TemplateImportPermitWriter permitWriter,
    IRegistryStore registryStore,
    IPermitTypeStore permitStore,
    IPermitGroupStore groupStore,
    Permits.Groups.PermitGroupSnapshotCache groupCache,
    ITemplateVersionStore versions,
    IMetadataCache metadataCache,
    IUnitOfWork uow,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IFormulaEngine? formulaEngine = null,
    IPermitRegistryIndex? permitIndex = null)
{
    /// <summary>Право (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Import";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string ImportedEventType = "TemplatePackageImported";

    /// <summary>Права ручного шляху на опис довідника (створення чи доповнення з публікацією).</summary>
    public static readonly IReadOnlyList<string> RegistryDefinitionPermissions = ["Registry.EditDefinition", "Registry.Publish"];

    /// <summary>Право ручного шляху на записи довідника.</summary>
    public const string RegistryDataPermission = "Registry.EditData";

    /// <summary>Право ручного шляху на склад типу дозволу й групи (заведення, чернетка, нова версія, група).</summary>
    public const string PermitEditPermission = Permits.CreatePermitTypeHandler.Permission;

    /// <summary>Право ручного шляху на публікацію типу дозволу.</summary>
    public const string PermitPublishPermission = Permits.PublishPermitTypeHandler.Permission;

    /// <summary>Право ручного запису прив'язки розрахунку (D-588) — для пакета, що несе прив'язки.</summary>
    public const string CalculationBindingPermission = Calculations.SaveCalculationBindingHandler.Permission;

    /// <summary>Будує план; для запису ще й звіряє хеш, блокери — і пише.</summary>
    /// <param name="request">Пакет, згоди, хеш плану.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-REQ-0422</c> — формат чи межі; <c>ECR-TMPL-0422</c> — блокери;
    /// <c>ECR-TMPL-0409</c> — план застарів чи номер версії зайняли паралельно.
    /// </exception>
    public async Task<TemplateImportReportDto> HandleAsync(TemplateImportRequest request, bool dryRun, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        TemplatePackageLimits.Validate(request?.Package);
        var package = request!.Package;

        // ⛔ План порівнює пакет з наявними довідниками й типами дозволів, тож без права читати довідники його не дають
        // (ні сухий прогін, ні запис): інакше `same/differs` було б способом дізнатись про довідник, якого не бачиш.
        var dependsOnRegistries = package.Dependencies.Registries.Count + package.Dependencies.PermitTypes.Count
            + package.Dependencies.PermitGroups.Count > 0;
        if (dependsOnRegistries)
        {
            await PermissionCheck.RequireAsync(access, currentUser, ExportTemplatePackageHandler.RegistryReadPermission, ct).ConfigureAwait(false);
        }

        var current = await state.ReadAsync(package, ct).ConfigureAwait(false);
        var inaccessible = await InaccessibleAsync(package, current, ct).ConfigureAwait(false);
        var report = TemplateImportPlanner.Plan(package, current, request.Accept, formulaEngine, inaccessible);
        var bindingCount = package.TemplateVersion.CalculationBindings?.Count ?? 0;
        report = report with { MissingPermissions = MissingPermissions(report, profile, bindingCount > 0) };
        if (dryRun)
        {
            return report;
        }

        if (!string.Equals(request.PlanHash, report.PlanHash, StringComparison.Ordinal))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateFrozen,
                "План імпорту застарів (стан бази змінився з часу сухого прогону): перегляньте новий звіт. Нічого не записано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.templateImportPlanStale",
                    ["report"] = report,
                });
        }

        // Written is what the plan showed: a package from before the field roles gets them back here too.
        package = TemplatePackageFormerRoles.Fill(package).Package;
        var final = report with { DryRun = false };
        if (final.Outcome == "unchanged")
        {
            return final;
        }

        if (final.Blockers.Count > 0)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Імпорт пакета шаблону відхилено: блокерів — {final.Blockers.Count.ToString(CultureInfo.InvariantCulture)}. Нічого не записано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.templateImportBlocked",
                    ["count"] = final.Blockers.Count.ToString(CultureInfo.InvariantCulture),
                    ["report"] = final,
                });
        }

        var writes = DependencyWrites(final, package, request.Accept);
        var (createRegistries, extendRegistries) = (writes.CreateRegistries, writes.ExtendRegistries);
        await RequireDependencyRightsAsync(writes, ct).ConfigureAwait(false);

        // ⛔ D-588: прив'язки розрахунку пише імпорт — те саме право, що й ручний запис прив'язки; без нього — 403 ДО
        // транзакції (жодної чернетки без прив'язок, які пакет несе).
        if (bindingCount > 0)
        {
            await PermissionCheck.RequireAsync(access, currentUser, CalculationBindingPermission, ct).ConfigureAwait(false);
        }

        var userId = currentUser.UserId ?? profile.UserId;
        var now = clock.UtcNow;
        TemplateImportWriteResult? written = null;
        await uow.ExecuteInTransactionAsync(
            async innerCt =>
            {
                // Спершу залежності (лише додавання), потім чернетка: вона посилається на них кодами.
                await registryWriter.WriteAsync(createRegistries, extendRegistries, innerCt).ConfigureAwait(false);
                await permitWriter.WriteAsync(
                    package, writes.CreateTypes, writes.ExtendTypes, writes.CreateGroups, writes.ExtendGroups, innerCt).ConfigureAwait(false);
                written = await writer.WriteAsync(package, final.Template.Version, userId, now, innerCt).ConfigureAwait(false);

                // ⛔ Результатна подія — у ТІЙ САМІЙ транзакції: відкат імпорту забирає й подію.
                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        now,
                        ImportedEventType,
                        TargetUserId: null,
                        TargetRoleId: null,
                        JsonSerializer.Serialize(new
                        {
                            templateCode = package.Template.Code,
                            version = final.Template.Version,
                            mode = final.Template.Mode,
                            templateVersionId = written.TemplateVersionId,
                            packageSha256 = final.PackageSha256,
                            createdDependencies = createRegistries.Select(r => r.Code).ToArray(),
                            extendedDependencies = extendRegistries.Select(r => r.Code).ToArray(),
                            createdPermitTypes = writes.CreateTypes.Select(t => t.Code).ToArray(),
                            extendedPermitTypes = writes.ExtendTypes.Select(t => t.Code).ToArray(),
                            createdPermitGroups = writes.CreateGroups.Select(g => g.Code).ToArray(),
                            extendedPermitGroups = writes.ExtendGroups.Select(g => g.Code).ToArray(),
                            sheets = final.Template.Sheets,
                            columns = final.Template.Columns,
                            rows = final.Template.Rows,

                            // D-588: прив'язки — одним лічильником тут, а не записом журналу структури на кожну (так само
                            // мовчить і клонування версії, що їх копіює); склад видно з пакета за SHA-256.
                            calculationBindings = final.Template.CalculationBindings,
                            calculationBindingsInactive = final.Template.CalculationBindingsByMethodology.Sum(m => m.Inactive),
                        }),
                        userId,
                        currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // ⚠ Лише ПІСЛЯ коміту (відкат сюди не доходить — виняток вище): кеші і перевірки публікації по збереженій чернетці.
        // Обробники дозволів скинули свої кеші ще ДО коміту (у своєму блоці) — повторне скидання тут бачить уже закомічене.
        await metadataCache.InvalidateAsync(written!.TemplateVersionId, ct).ConfigureAwait(false);
        if (writes.HasPermitWrites)
        {
            permitIndex?.Invalidate();
            groupCache.Invalidate();
        }

        var publishBlockers = await PublishBlockersAsync(written.TemplateVersionId, ct).ConfigureAwait(false);

        return final with
        {
            Applied = true,
            Outcome = "created",
            TemplateVersionId = written.TemplateVersionId,
            PublishBlockers = publishBlockers,
            PublishBlockersPartial = true, // ⚠ лише вирази формул (`PublishChecks.Run`), без типів/одиниць і правил публікації
            Renames = [.. final.Renames.Where(r => r.Kind != "relation"), .. written.Renames],
        };
    }

    /// <summary>
    /// Наявні довідники, типи й групи дозволів, на які в викликача заборона читання (та сама перевірка, що в експорті:
    /// <see cref="Registries.RegistryAccess"/>, рівень Read; заборона виграє). Їхній вміст у план не потрапляє.
    /// </summary>
    private async Task<TemplateImportInaccessible> InaccessibleAsync(
        TemplatePackageDto package, TemplateImportState current, CancellationToken ct)
    {
        var registries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var registry in current.Registries)
        {
            var definition = await registryStore.FindDefinitionAsync(registry.Code, ct).ConfigureAwait(false);
            if (definition is not null && !await CanReadAsync(definition.Id, ct).ConfigureAwait(false))
            {
                registries.Add(registry.Code);
            }
        }

        // Only a difference that refuses the import has such codes.
        foreach (var code in TemplateImportPlanner.RegistriesReferredElsewhere(package, current))
        {
            var definition = await registryStore.FindDefinitionAsync(code, ct).ConfigureAwait(false);
            if (definition is null || !await CanReadAsync(definition.Id, ct).ConfigureAwait(false))
            {
                registries.Add(code);
            }
        }

        foreach (var type in current.PermitTypes)
        {
            if (await permitStore.FindByCodeAsync(type.Code, ct).ConfigureAwait(false) is { } found
                && !await CanReadAsync(found.HeaderRegistryDefId, ct).ConfigureAwait(false))
            {
                types.Add(type.Code);
            }
        }

        foreach (var group in current.PermitGroups)
        {
            if (await groupStore.FindByCodeAsync(group.Code, ct).ConfigureAwait(false) is { } found
                && !await CanReadAsync(found.RegistryDefId, ct).ConfigureAwait(false))
            {
                groups.Add(group.Code);
            }
        }

        return new TemplateImportInaccessible(registries, types, groups);
    }

    private async Task<bool> CanReadAsync(int registryDefId, CancellationToken ct)
    {
        try
        {
            await Registries.RegistryAccess
                .RequireAsync(access, currentUser, ExportTemplatePackageHandler.RegistryReadPermission, Domain.Enums.GrantLevel.Read, registryDefId, ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is AccessDeniedException or NotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Права, яких бракує для залежностей, що потребують згоди: опис довідника — <c>Registry.EditDefinition</c> і
    /// <c>Registry.Publish</c>, записи — <c>Registry.EditData</c>; типи й групи дозволів — <c>Permit.EditType</c> і
    /// <c>Permit.PublishType</c>; прив'язки розрахунку (D-588) — <c>Calculation.EditRule</c>. Лише глобальні права: ресурсні гранти й заборони на довідник перевіряє запис.
    /// </summary>
    private static List<string> MissingPermissions(TemplateImportReportDto report, AccessProfile profile, bool hasBindings)
    {
        var needed = new SortedSet<string>(StringComparer.Ordinal);
        if (hasBindings)
        {
            needed.Add(CalculationBindingPermission);
        }

        foreach (var registry in report.Registries.Where(r => r.OwnedBy is null).Where(NeedsWrite))
        {
            var items = registry.Additions?.Items ?? [];
            if (registry.Status == "missing" || items.Any(i => !i.StartsWith("entry:", StringComparison.Ordinal)))
            {
                needed.UnionWith(RegistryDefinitionPermissions);
            }

            if (registry.Status == "differs")
            {
                needed.Add(Registries.GetRegistryDefinitionHandler.Permission);
                needed.UnionWith(RegistryDefinitionPermissions);
            }

            if (registry.Status == "missing" || items.Any(i => i.StartsWith("entry:", StringComparison.Ordinal)))
            {
                needed.Add(RegistryDataPermission);
            }
        }

        if (report.PermitTypes.Concat(report.PermitGroups).Any(NeedsWrite))
        {
            needed.Add(PermitEditPermission);
        }

        // Публікація — для кожного типу, крім створення ніколи не опублікованого (лише заведення, без доданого).
        if (report.PermitTypes.Where(NeedsWrite).Any(t => t.Status == "differs" || t.Additions is { Total: > 0 }))
        {
            needed.Add(PermitPublishPermission);
        }

        return [.. needed.Where(p => !PermissionCheck.IsGranted(profile, p))];
    }

    private static bool NeedsWrite(TemplateImportDependencyDto d)
        => d.Status == "missing" || (d.Status == "differs" && d.Additions is not null);

    /// <summary>Залежності, на які дано згоду й які треба записати.</summary>
    private sealed record Writes(
        List<TemplatePackageRegistryDto> CreateRegistries,
        List<TemplatePackageRegistryDto> ExtendRegistries,
        List<TemplatePackagePermitTypeDto> CreateTypes,
        List<TemplatePackagePermitTypeDto> ExtendTypes,
        List<TemplatePackagePermitGroupDto> CreateGroups,
        List<TemplatePackagePermitGroupDto> ExtendGroups)
    {
        public bool HasPermitWrites => CreateTypes.Count + ExtendTypes.Count + CreateGroups.Count + ExtendGroups.Count > 0;
    }

    /// <summary>
    /// Залежності, на які дано згоду й які треба записати: довідники (створити / доповнити; без реєстрів типів і груп
    /// дозволів — їх пише ручний шлях власника), типи й групи дозволів (створити / доповнити).
    /// </summary>
    private static Writes DependencyWrites(TemplateImportReportDto report, TemplatePackageDto package, TemplateImportAcceptDto? accept)
    {
        var createRegistries = new HashSet<string>(accept?.CreateRegistries ?? [], StringComparer.OrdinalIgnoreCase);
        var extendRegistries = new HashSet<string>(accept?.ExtendRegistries ?? [], StringComparer.OrdinalIgnoreCase);
        var createPermits = new HashSet<string>(accept?.CreatePermitTypes ?? [], StringComparer.OrdinalIgnoreCase);
        var extendPermits = new HashSet<string>(accept?.ExtendPermitTypes ?? [], StringComparer.OrdinalIgnoreCase);
        var byCode = package.Dependencies.Registries.ToDictionary(r => r.Code, StringComparer.OrdinalIgnoreCase);
        var types = package.Dependencies.PermitTypes.ToDictionary(t => t.Code, StringComparer.OrdinalIgnoreCase);
        var groups = package.Dependencies.PermitGroups.ToDictionary(g => g.Code, StringComparer.OrdinalIgnoreCase);

        static bool Create(TemplateImportDependencyDto d, HashSet<string> accepted) => d.Status == "missing" && accepted.Contains(d.Code);

        static bool Extend(TemplateImportDependencyDto d, HashSet<string> accepted)
            => d.Status == "differs" && d.Additions is not null && accepted.Contains(d.Code);

        var registries = report.Registries.Where(d => d.OwnedBy is null).ToList();
        return new Writes(
            [.. registries.Where(d => Create(d, createRegistries)).Select(d => byCode[d.Code])],
            [.. registries.Where(d => Extend(d, extendRegistries)).Select(d => byCode[d.Code])],
            [.. report.PermitTypes.Where(d => Create(d, createPermits)).Select(d => types[d.Code])],
            [.. report.PermitTypes.Where(d => Extend(d, extendPermits)).Select(d => types[d.Code])],
            [.. report.PermitGroups.Where(d => Create(d, createPermits)).Select(d => groups[d.Code])],
            [.. report.PermitGroups.Where(d => Extend(d, extendPermits)).Select(d => groups[d.Code])]);
    }

    /// <summary>
    /// ⛔ ДО будь-якого запису — права викликача на кожну залежність, яку він погодив записати, рівно ті, що вимагає ручний
    /// шлях: створення довідника — <c>Registry.EditDefinition</c> і <c>Registry.Publish</c> (опис публікується одразу) і
    /// <c>Registry.EditData</c>, якщо є записи; доповнення — <c>Registry.View</c> (читання опису), опис — ті самі два, записи —
    /// <c>Registry.EditData</c> або грант запису на ЦЕЙ довідник (<see cref="Registries.RegistryAccess"/>; заборона виграє).
    /// Відмова — <c>403</c> з кодом права (не довідника). Обробники під транзакцією перевіряють ще раз.
    /// </summary>
    private async Task RequireDependencyRightsAsync(Writes writes, CancellationToken ct)
    {
        var (create, extend) = (writes.CreateRegistries, writes.ExtendRegistries);
        if (create.Count > 0)
        {
            foreach (var permission in RegistryDefinitionPermissions)
            {
                await PermissionCheck.RequireAsync(access, currentUser, permission, ct).ConfigureAwait(false);
            }

            if (create.Any(r => r.Entries.Count > 0))
            {
                await PermissionCheck.RequireAsync(access, currentUser, RegistryDataPermission, ct).ConfigureAwait(false);
            }
        }

        foreach (var registry in extend)
        {
            await PermissionCheck.RequireAsync(access, currentUser, Registries.GetRegistryDefinitionHandler.Permission, ct).ConfigureAwait(false);
            foreach (var permission in RegistryDefinitionPermissions)
            {
                await PermissionCheck.RequireAsync(access, currentUser, permission, ct).ConfigureAwait(false);
            }

            var definition = await registryStore.FindDefinitionAsync(registry.Code, ct).ConfigureAwait(false);
            if (definition is null)
            {
                continue;
            }

            try
            {
                await Registries.RegistryAccess
                    .RequireAsync(access, currentUser, RegistryDataPermission, Domain.Enums.GrantLevel.Write, definition.Id, ct)
                    .ConfigureAwait(false);
            }
            catch (NotFoundException)
            {
                // Заборона на довідник: відповідь — нестача права, без назви довідника (S18).
                throw PermissionCheck.Denied(RegistryDataPermission);
            }
        }

        // Типи й групи дозволів: заведення, чернетка, нова версія й групи — Permit.EditType; публікація — Permit.PublishType.
        if (writes.HasPermitWrites)
        {
            var profile = await PermissionCheck.RequireAsync(access, currentUser, PermitEditPermission, ct).ConfigureAwait(false);
            if (writes.CreateTypes.Any(t => t.Status == Domain.Enums.PermitTypeStatus.Published) || writes.ExtendTypes.Count > 0)
            {
                await PermissionCheck.RequireAsync(access, currentUser, PermitPublishPermission, ct).ConfigureAwait(false);
            }

            // Заборона на реєстр наявного типу чи групи: ручний шлях відповів би «не знайдено» — тут нестача права без назви (S18).
            foreach (var type in writes.ExtendTypes)
            {
                if (await permitStore.FindByCodeAsync(type.Code, ct).ConfigureAwait(false) is { } found
                    && Registries.RegistryAccess.IsDenied(profile, found.HeaderRegistryDefId))
                {
                    throw PermissionCheck.Denied(PermitEditPermission);
                }
            }

            foreach (var group in writes.ExtendGroups)
            {
                if (await groupStore.FindByCodeAsync(group.Code, ct).ConfigureAwait(false) is { } found
                    && Registries.RegistryAccess.IsDenied(profile, found.RegistryDefId))
                {
                    throw PermissionCheck.Denied(PermitEditPermission);
                }
            }
        }
    }

    private async Task<IReadOnlyList<TemplateImportIssueDto>> PublishBlockersAsync(int templateVersionId, CancellationToken ct)
    {
        if (formulaEngine is null)
        {
            return [];
        }

        // ⚠ Лише читання: збережену чернетку проганяють ті самі перевірки виразів, що й публікація (`PublishChecks.Run`);
        // їхні зауваження чернетку не відкочують — показуються як «блокери публікації».
        var version = await versions.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);
        return [.. PublishChecks.Run(version, formulaEngine)
            .Take(TemplateImportPlanner.ListCap)
            .Select(d => TemplateImportMessages.Finding(
                "publishCheck", "publishCheck", d.Code, d.Message, d, ("code", d.Code), ("message", d.Message)))];
    }
}
