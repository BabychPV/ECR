using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;

namespace Ecr.Application.Projects;

/// <summary>
/// F250: the one question of every door that puts a project and a version of a template together (<see cref="MonthColumnFit"/>): a new project, a
/// template added to one, a copy, and the move of its documents to another version.
/// </summary>
/// <remarks>
/// One command, and only for a project of quarters or of periods of its own; a project of months or of years asks nothing. The project of the next year
/// is not asked about: it takes the versions its predecessor has.
/// </remarks>
public static class MonthColumnGuard
{
    /// <summary>The key of the refusal.</summary>
    public const string MessageKey = "err.ECR-TMPL-0422.monthColumnsNeedMonths";

    /// <summary>The key of the refusal of a move: the project is there already, so the way out is another version, not another project.</summary>
    public const string MoveMessageKey = "err.ECR-TMPL-0422.moveBringsMonthColumns";

    /// <summary>The first of the versions the periods have no place for; <c>null</c> - all fit.</summary>
    /// <param name="store">Versions; <c>null</c> - a handler built without them asks nothing.</param>
    /// <param name="kind">The periods of the project.</param>
    /// <param name="versionIds">The versions it is to take.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<TemplateVersionName?> FindMisfitAsync(
        ITemplateVersionStore? store, PeriodKind kind, IReadOnlyCollection<int> versionIds, CancellationToken ct)
        => store is null || versionIds.Count == 0 || MonthColumnFit.Holds(kind)
            ? null
            : await store.FindWithMonthColumnsAsync(versionIds, ct).ConfigureAwait(false);

    /// <summary>Refuses if one of the versions does not fit.</summary>
    /// <param name="store">As in <see cref="FindMisfitAsync"/>.</param>
    /// <param name="kind">The periods of the project.</param>
    /// <param name="versionIds">The versions it is to take.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-TMPL-0422</c>, <see cref="MessageKey"/>.</exception>
    public static async Task EnsureFitsAsync(
        ITemplateVersionStore? store, PeriodKind kind, IReadOnlyCollection<int> versionIds, CancellationToken ct)
    {
        if (await FindMisfitAsync(store, kind, versionIds, ct).ConfigureAwait(false) is { } misfit)
        {
            throw Refusal(misfit);
        }
    }

    /// <summary>The refusal: which template, why, and what to take instead.</summary>
    /// <param name="misfit">The version that does not fit.</param>
    /// <param name="messageKey"><see cref="MessageKey"/> or <see cref="MoveMessageKey"/>.</param>
    public static BusinessRuleException Refusal(TemplateVersionName misfit, string messageKey = MessageKey)
    {
        ArgumentNullException.ThrowIfNull(misfit);

        return new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Template {misfit.TemplateCode} {misfit.Version} has columns for single months; the periods of the project are longer than a month.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = messageKey,
                ["templateCode"] = misfit.TemplateCode,
                ["version"] = misfit.Version,
            });
    }
}
