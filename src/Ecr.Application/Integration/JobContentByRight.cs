using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Integration;

/// <summary>
/// What a person is told of a job that is theirs because they queued it or asked for it: its state always, its words, names and numbers only
/// while they may still read what it worked on. Who may see the jobs of everybody is not narrowed here.
/// </summary>
internal sealed class JobContentByRight(IAccessDecisionService access, AccessProfile profile)
{
    private readonly HashSet<long> _closed = [];

    private bool SeesAll => PermissionCheck.IsGranted(profile, GetJobStatusHandler.Permission);

    /// <summary>Reads the rights on all documents of a page at once.</summary>
    /// <param name="documentIds">Documents of the jobs.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task ReadAsync(IEnumerable<long?> documentIds, CancellationToken ct)
    {
        var ids = documentIds.OfType<long>().Distinct().ToList();
        if (ids.Count == 0 || SeesAll)
        {
            return;
        }

        // A document that is no longer there is not in the answer: it has no name to give away, and its job stays as it was.
        var decisions = await access.CanReadDocumentsAsync(profile, ids, ct).ConfigureAwait(false);
        _closed.UnionWith(ids.Where(id => decisions.TryGetValue(id, out var decision) && !decision.IsAllowed));
    }

    /// <summary>Whether only the state of the job may be told.</summary>
    /// <param name="documentId">Document of the job.</param>
    /// <param name="projectId">Project of a job that has no document; <c>null</c> - it belongs to none.</param>
    public bool Hides(long? documentId, int? projectId)
        => documentId is { } document
            ? _closed.Contains(document)
            : projectId is { } project && !SeesAll && !profile.SeesDocumentsOf(project)
              && !PermissionCheck.IsGrantedIn(profile, Calculations.RunCalculationHandler.Permission, project)
              && !PermissionCheck.IsGrantedIn(profile, Projects.Archive.UnarchiveProjectHandler.ManagePermission, project);

    /// <summary>The state a person is told, with the warning or the parts still running behind it.</summary>
    /// <param name="state">Stored state.</param>
    /// <param name="message">Stored message.</param>
    /// <param name="fanOut">The jobs this one has queued.</param>
    public static string? StateOf(string state, string? message, FanOutStatus? fanOut)
        => fanOut?.EffectiveStateOf(state) ?? JobCompletionWarning.EffectiveStateOf(state, message);

    /// <summary>The job of a list without what the person may not see.</summary>
    /// <param name="job">Job of the list.</param>
    public JobSummary Shown(JobSummary job)
        => Hides(job.DocumentId, job.ProjectId)
            ? job with
            {
                CreatedByDisplayName = null, Message = null, DocumentKey = null, DocumentNameL10n = null, ProjectCode = null, FanOut = null,

                // The state is told in full: "with warnings" and "parts still run" are read from what is taken away here.
                EffectiveState = StateOf(job.State, job.Message, job.FanOut),
            }
            : job;
}
