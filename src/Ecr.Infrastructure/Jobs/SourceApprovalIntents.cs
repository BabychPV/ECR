using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The intents of <c>itg.RecalcOutbox</c> written when a source sheet is approved or returned, or when a source is read in another state,
/// as the target of the job they turn into
/// (<see cref="Application.Ports.RegistryImpactRecalculationTarget.ForDirectSourceChange"/>): the submit gate treats both alike.
/// </summary>
/// <remarks>
/// The key of <see cref="RecalcIntents.SourceState"/> is the target already. For an approved or returned sheet the rules of
/// <see cref="SourceApprovalChangeTrigger.ApplyApprovalChangeAsync"/>: only a source that is read approved and recalculates its dependents. The confirmed "approved dependents too" is not in the target: it may be dropped at the dispatch, and then an approved
/// dependent keeps its old number.
/// </remarks>
internal static class SourceApprovalIntents
{
    /// <summary>The kinds, as a list of SQL literals.</summary>
    public const string Kinds = $"'{RecalcIntents.SourceApproval}', '{RecalcIntents.SourceState}'";

    /// <summary>SQL of the target of the intent <c>o</c>; no row - it queues nothing.</summary>
    private static readonly string TargetSql = $"""
        SELECT CONCAT(N'src-t', v.TemplateId, N'-y', act.periodKey / 100,
                      CASE WHEN p.PeriodKind = {(int)PeriodKind.Monthly} THEN CONCAT(N'-m', act.periodKey % 100) END,
                      N'-p', d.ProjectId) AS TargetKey
          FROM OPENJSON(CASE WHEN ISJSON(o.PayloadJson) = 1 THEN o.PayloadJson END)
               WITH (documentId bigint, sheetDefId int, periodKey int) AS act
          JOIN cfg.SheetDef AS s ON s.Id = act.sheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.Template AS t ON t.Id = v.TemplateId
          JOIN doc.Document AS d ON d.Id = act.documentId
          JOIN doc.Project AS p ON p.Id = d.ProjectId
         WHERE o.Kind = '{RecalcIntents.SourceApproval}'
           AND t.SourceState = {(int)DocumentSourceState.ApprovedOnly} AND t.SourceRecalculateDependents = 1
        UNION ALL
        SELECT o.DedupKey WHERE o.Kind = '{RecalcIntents.SourceState}'
        """;

    /// <summary>Rows <c>(TargetKey, Id, Attempts, AvailableAt)</c> of the unclaimed intents.</summary>
    public static readonly string WaitingSql = $"""
        SELECT approval.TargetKey, o.Id, o.Attempts, o.AvailableAt
          FROM itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind)))
         CROSS APPLY ({TargetSql}) AS approval
         WHERE o.Kind IN ({Kinds}) AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    /// <summary>Joins the target to a claimed intent <c>o</c>; an intent of another kind is not looked up.</summary>
    public static readonly string OfClaimedSql =
        $"\n         OUTER APPLY ({TargetSql}) AS approval\n";
}
