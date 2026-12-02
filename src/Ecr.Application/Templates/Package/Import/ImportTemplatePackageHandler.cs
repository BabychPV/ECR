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
/// ⚠ Створення й доповнення ЗАЛЕЖНОСТЕЙ (довідників, типів і груп дозволів) у цій збірці ще не виконується (слайс 2b-1):
/// запис зі згодою на залежність, яку довелося б писати, відмовляє <c>422 templateImportDependencyWriteUnavailable</c> і
/// нічого не пише. Чернетка над наявними залежностями пишеться атомарно.
/// </para>
/// </remarks>
public sealed class ImportTemplatePackageHandler(
    ITemplateImportStateReader state,
    ITemplatePackageDraftWriter writer,
    ITemplateVersionStore versions,
    IMetadataCache metadataCache,
    IUnitOfWork uow,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IFormulaEngine? formulaEngine = null)
{
    /// <summary>Право (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Import";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string ImportedEventType = "TemplatePackageImported";

    /// <summary>Права ручного шляху на опис довідника (створення чи доповнення з публікацією).</summary>
    public static readonly IReadOnlyList<string> RegistryDefinitionPermissions = ["Registry.EditDefinition", "Registry.Publish"];

    /// <summary>Право ручного шляху на записи довідника.</summary>
    public const string RegistryDataPermission = "Registry.EditData";

    /// <summary>Права ручного шляху на типи й групи дозволів.</summary>
    public static readonly IReadOnlyList<string> PermitPermissions = ["Permit.EditType", "Permit.PublishType"];

    /// <summary>Будує план; для запису ще й звіряє хеш, блокери — і пише.</summary>
    /// <param name="request">Пакет, згоди, хеш плану.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-REQ-0422</c> — формат чи межі; <c>ECR-TMPL-0422</c> — блокери чи запис залежностей недоступний;
    /// <c>ECR-TMPL-0409</c> — план застарів чи номер версії зайняли паралельно.
    /// </exception>
    public async Task<TemplateImportReportDto> HandleAsync(TemplateImportRequest request, bool dryRun, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        TemplatePackageLimits.Validate(request?.Package);
        var package = request!.Package;

        var current = await state.ReadAsync(package, ct).ConfigureAwait(false);
        var report = TemplateImportPlanner.Plan(package, current, request.Accept, formulaEngine);
        report = report with { MissingPermissions = MissingPermissions(report, profile) };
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

        var writes = DependencyWrites(final, request.Accept);
        if (writes.Count > 0)
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                "Створення й доповнення залежностей імпортом у цій збірці ще недоступне: створіть їх вручну або зніміть згоду. Нічого не записано.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.templateImportDependencyWriteUnavailable",
                    ["codes"] = string.Join(", ", writes),
                    ["report"] = final,
                });
        }

        var userId = currentUser.UserId ?? profile.UserId;
        var now = clock.UtcNow;
        TemplateImportWriteResult? written = null;
        await uow.ExecuteInTransactionAsync(
            async innerCt =>
            {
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
                            createdDependencies = Array.Empty<string>(),
                            extendedDependencies = Array.Empty<string>(),
                            sheets = final.Template.Sheets,
                            columns = final.Template.Columns,
                            rows = final.Template.Rows,
                        }),
                        userId,
                        currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // ⚠ Лише ПІСЛЯ коміту (відкат сюди не доходить — виняток вище): кеш і перевірки публікації по збереженій чернетці.
        await metadataCache.InvalidateAsync(written!.TemplateVersionId, ct).ConfigureAwait(false);
        var publishBlockers = await PublishBlockersAsync(written.TemplateVersionId, ct).ConfigureAwait(false);

        return final with
        {
            Applied = true,
            Outcome = "created",
            TemplateVersionId = written.TemplateVersionId,
            PublishBlockers = publishBlockers,
            Renames = [.. final.Renames.Where(r => r.Kind != "relation"), .. written.Renames],
        };
    }

    /// <summary>
    /// Права, яких бракує для залежностей, що потребують згоди: опис довідника — <c>Registry.EditDefinition</c> і
    /// <c>Registry.Publish</c>, записи — <c>Registry.EditData</c>; типи й групи дозволів — <c>Permit.EditType</c> і
    /// <c>Permit.PublishType</c>. Лише глобальні права: ресурсні гранти й заборони на довідник перевіряє запис.
    /// </summary>
    private static List<string> MissingPermissions(TemplateImportReportDto report, AccessProfile profile)
    {
        var needed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var registry in report.Registries.Where(NeedsWrite))
        {
            var items = registry.Additions?.Items ?? [];
            if (registry.Status == "missing" || items.Any(i => !i.StartsWith("entry:", StringComparison.Ordinal)))
            {
                needed.UnionWith(RegistryDefinitionPermissions);
            }

            if (registry.Status == "missing" || items.Any(i => i.StartsWith("entry:", StringComparison.Ordinal)))
            {
                needed.Add(RegistryDataPermission);
            }
        }

        if (report.PermitTypes.Concat(report.PermitGroups).Any(NeedsWrite))
        {
            needed.UnionWith(PermitPermissions);
        }

        return [.. needed.Where(p => !PermissionCheck.IsGranted(profile, p))];
    }

    private static bool NeedsWrite(TemplateImportDependencyDto d)
        => d.Status == "missing" || (d.Status == "differs" && d.Additions is not null);

    /// <summary>Залежності, на які дано згоду й які довелося б записати.</summary>
    private static List<string> DependencyWrites(TemplateImportReportDto report, TemplateImportAcceptDto? accept)
    {
        if (accept is null)
        {
            return [];
        }

        var create = new HashSet<string>(
            (accept.CreateRegistries ?? []).Concat(accept.CreatePermitTypes ?? []), StringComparer.OrdinalIgnoreCase);
        var extend = new HashSet<string>(
            (accept.ExtendRegistries ?? []).Concat(accept.ExtendPermitTypes ?? []), StringComparer.OrdinalIgnoreCase);

        return [.. report.Registries.Concat(report.PermitTypes).Concat(report.PermitGroups)
            .Where(d => (d.Status == "missing" && create.Contains(d.Code))
                        || (d.Status == "differs" && d.Additions is not null && extend.Contains(d.Code)))
            .Select(d => d.Code)];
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
            .Select(d => new TemplateImportIssueDto("publishCheck", d.Code, d.Message))];
    }
}
