using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using NSubstitute;

namespace Ecr.Application.Tests.Workflow;

/// <summary>A substitute of the access service answers its batches as it answers the same questions one by one.</summary>
internal static class AccessBatches
{
    /// <summary>Joins the batches of <paramref name="access"/> to its single questions, whenever those are set up.</summary>
    /// <param name="access">The substitute.</param>
    public static void AnswerBatchesOneByOne(this IAccessDecisionService access)
    {
        access.BuildProfilesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => ProfilesAsync(access, call.Arg<IReadOnlyCollection<int>>(), call.Arg<CancellationToken>()));
        access.CanApproveManyAsync(
                Arg.Any<IReadOnlyList<AccessProfile>>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<long?>(),
                Arg.Any<KnownStepRole?>(), Arg.Any<CancellationToken>())
            .Returns(call => DecisionsAsync(
                access, call.Arg<IReadOnlyList<AccessProfile>>(), call.ArgAt<long>(1), call.ArgAt<int>(2), call.ArgAt<PeriodKey>(3), call.Arg<CancellationToken>()));
        access.CanReadDocumentOfManyAsync(Arg.Any<IReadOnlyList<AccessProfile>>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => ReadsAsync(access, call.Arg<IReadOnlyList<AccessProfile>>(), call.ArgAt<long>(1), call.Arg<CancellationToken>()));
        access.ReadScopeOfManyAsync(Arg.Any<IReadOnlyList<AccessProfile>>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => ScopesAsync(access, call.Arg<IReadOnlyList<AccessProfile>>(), call.ArgAt<long>(1), call.Arg<CancellationToken>()));
    }

    private static async Task<IReadOnlyList<DocumentReadScope>> ScopesAsync(
        IAccessDecisionService access, IReadOnlyList<AccessProfile> profiles, long documentId, CancellationToken ct)
    {
        var result = new List<DocumentReadScope>(profiles.Count);
        foreach (var profile in profiles)
        {
            result.Add(await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false));
        }

        return result;
    }

    private static async Task<IReadOnlyList<EditDecision>> ReadsAsync(
        IAccessDecisionService access, IReadOnlyList<AccessProfile> profiles, long documentId, CancellationToken ct)
    {
        var result = new List<EditDecision>(profiles.Count);
        foreach (var profile in profiles)
        {
            result.Add(await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false));
        }

        return result;
    }

    private static async Task<IReadOnlyDictionary<int, AccessProfile>> ProfilesAsync(
        IAccessDecisionService access, IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        var result = new Dictionary<int, AccessProfile>();
        foreach (var id in userIds)
        {
            result[id] = await access.BuildProfileAsync(id, ct).ConfigureAwait(false);
        }

        return result;
    }

    private static async Task<IReadOnlyList<EditDecision>> DecisionsAsync(
        IAccessDecisionService access, IReadOnlyList<AccessProfile> profiles, long documentId, int sheetDefId, PeriodKey period, CancellationToken ct)
    {
        var result = new List<EditDecision>(profiles.Count);
        foreach (var profile in profiles)
        {
            result.Add(await access.CanApproveAsync(profile, documentId, sheetDefId, period, ct).ConfigureAwait(false));
        }

        return result;
    }
}
