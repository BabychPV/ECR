using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>What the step writes to the log of the start.</summary>
public sealed partial class RegistryUseCompletionBackfill
{
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Registry uses of published versions: added {Uses} records for {Versions} versions, finished: {Done}, not read: {Failed}. "
                  + "Nothing is queued.")]
    private static partial void LogFinished(ILogger logger, int uses, int versions, bool done, int failed);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Registry uses are not complete for template versions {Templates} and methodology versions {Methodologies}: a change of a "
                  + "registry they read without a record does not mark their months out of date. "
                  + "The next start tries them again, {MaxTries} tries in all.")]
    private static partial void LogFailed(ILogger logger, string templates, string methodologies, int maxTries);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Registry uses of {Count} published versions could not be read in {MaxTries} tries, and this build does not try them again: "
                  + "{Versions}. A change of a registry they read does not mark their months out of date. After such a change recalculate their "
                  + "documents by hand, or publish a new version of the template or methodology and move the documents to it. If the reason is "
                  + "removed, delete the row {Setting} of sys_ecr.SystemSetting and restart the service: all versions are read again.")]
    private static partial void LogGivenUp(ILogger logger, int count, int maxTries, string versions, string setting);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Registry uses of the {Kind} version {VersionId} were not recorded ({Type}: {Error}).")]
    private static partial void LogVersionFailed(ILogger logger, string kind, int versionId, string type, string error);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Registry uses of template version {VersionId}: {Count} formulas can't be parsed any more, so a change of a registry they "
                  + "read does not mark their months out of date. Correct them in a new version of the template: {Formulas}.")]
    private static partial void LogUnreadable(ILogger logger, int versionId, int count, string formulas);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Registry uses of published versions are recorded in the background now (jobs page). Until that job has ended, a change of a "
                  + "registry may leave months unmarked, as before this version.")]
    private static partial void LogQueued(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Registry uses after the tables of template version {TemplateVersionId} got their methodologies: added {Uses} records for "
                  + "{Versions} methodology versions; not read by now: {Failed}.")]
    private static partial void LogRefreshed(ILogger logger, int templateVersionId, int uses, int versions, int failed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registry uses of published versions: another instance records them now.")]
    private static partial void LogElsewhere(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Registry uses of published versions: stopped ({Type}: {Error}); the next start goes on from the same place.")]
    private static partial void LogStopped(ILogger logger, string type, string error);
}
