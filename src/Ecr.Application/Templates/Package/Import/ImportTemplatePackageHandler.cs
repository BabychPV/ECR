// src/Ecr.Application/Templates/Package/Import/ImportTemplatePackageHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Errors;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// <c>POST /api/v1/templates/import</c>: план імпорту пакета <c>ecr-template-package</c> v1 (DESIGN-TEMPLATE-PACKAGE-2026-12-02
/// §4) — шаблон, кожна залежність, блокери, вплив на SSRS і хеш плану. Право <c>Template.Import</c>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Порядок: право → межі пакета → стан бази → план. Межі — ДО читання бази: пакет, що перевищує стелю, не доходить до
/// порівняння тисяч записів.
/// </para>
/// <para>
/// ⚠ ЗАПИС (<c>dryRun=false</c>) у цій збірці ще не реалізовано (слайс 2a — лише план): після звірки <c>planHash</c>
/// (<c>409</c> з новим звітом, якщо стан змінився) і блокерів (<c>422</c> зі звітом) запит відмовляє
/// <c>422 err.ECR-TMPL-0422.templateImportApplyUnavailable</c> і нічого не пише. Повторний імпорт тотожної чернетки —
/// <c>unchanged</c> і без відмови.
/// </para>
/// </remarks>
public sealed class ImportTemplatePackageHandler(
    ITemplateImportStateReader state,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IFormulaEngine? formulaEngine = null)
{
    /// <summary>Право (`02-contracts.md` §9).</summary>
    public const string Permission = "Template.Import";

    /// <summary>Будує план; для запису ще й звіряє хеш і блокери.</summary>
    /// <param name="request">Пакет, згоди, хеш плану.</param>
    /// <param name="dryRun"><c>true</c> — лише звіт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-REQ-0422</c> — формат чи межі; <c>ECR-TMPL-0422</c> — блокери чи запис недоступний;
    /// <c>ECR-TMPL-0409</c> — план застарів.
    /// </exception>
    public async Task<TemplateImportReportDto> HandleAsync(TemplateImportRequest request, bool dryRun, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        TemplatePackageLimits.Validate(request?.Package);
        var package = request!.Package;

        var current = await state.ReadAsync(package, ct).ConfigureAwait(false);
        var report = TemplateImportPlanner.Plan(package, current, request.Accept, formulaEngine);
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

        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            "Запис імпорту пакета шаблону в цій збірці ще недоступний: доступний лише план (dryRun=true). Нічого не записано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.templateImportApplyUnavailable",
                ["report"] = final,
            });
    }
}
