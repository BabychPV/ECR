using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>The second occasion of the step: tables that got methodologies after these were published.</summary>
public sealed partial class RegistryUseCompletionBackfill
{
    /// <summary>
    /// Reads the published versions of the methodologies bound to a template version again and adds what they reach through its tables. The
    /// place of the work of the start stays as it is; a version that fails is kept with the failed ones for the next start.
    /// </summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many uses were added; <c>null</c> - the work of a start is going on, nothing was read.</returns>
    public async Task<int?> RefreshBoundAsync(int templateVersionId, CancellationToken ct)
    {
        await using var single = await SqlDistributedLock
            .TryAcquireAsync(
                db.Database.GetConnectionString() ?? throw new InvalidOperationException("The context has no connection string."),
                LockResource, ct)
            .ConfigureAwait(false);
        if (single is null)
        {
            return null;
        }

        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        && db.CalculationBindings.Any(b => b.MethodologyId == v.MethodologyId && b.IsActive
                                                           && db.TableDefs.Any(t => t.Id == b.TableDefId && db.SheetDefs.Any(
                                                               s => s.Id == t.SheetDefId && s.TemplateVersionId == templateVersionId))))
            .OrderBy(v => v.Id)
            .Select(v => v.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (versions.Count == 0)
        {
            return 0;
        }

        var state = await RegistryUseCompletionState.ReadAsync(db, StateKey, ct).ConfigureAwait(false)
                    ?? new RegistryUseCompletionState { Revision = Revision };
        state.StartBuild(Build);
        var run = new Progress { Total = versions.Count };
        foreach (var id in versions)
        {
            await OneAsync(state, state.Methodologies, id, run, ct, keepPlace: true).ConfigureAwait(false);
        }

        Log(l => LogRefreshed(l, templateVersionId, run.Uses, versions.Count, state.Methodologies.Failed.Count + state.Methodologies.GivenUp.Count));
        return run.Uses;
    }
}
