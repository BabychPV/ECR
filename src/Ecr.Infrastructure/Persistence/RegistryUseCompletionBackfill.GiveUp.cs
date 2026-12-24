using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-registry-use-retries: how long a version that can't be read is tried. A passing reason (a lock, a slow server) is gone after a few
/// starts; any other one is the version itself or the reader, and only another build changes the reader.
/// </summary>
public sealed partial class RegistryUseCompletionBackfill
{
    /// <summary>How often one build tries a version before it gives it up.</summary>
    internal const int MaxTries = 3;

    /// <summary>Length of a reason kept in the state: its beginning tells what is wrong.</summary>
    private const int ReasonLength = 300;

    /// <summary>The build that works now.</summary>
    internal static string CurrentBuild { get; } =
        typeof(RegistryUseCompletionBackfill).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? string.Empty;

    /// <summary>Tests only: another build.</summary>
    internal string Build { get; init; } = CurrentBuild;

    /// <summary>How many published versions have no complete record, for the health page.</summary>
    /// <param name="db">Database.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Versions that failed: those that are tried again and those that were given up.</returns>
    public static async Task<int> CountUnreadAsync(EcrDbContext db, CancellationToken ct)
        => (await RegistryUseCompletionState.ReadAsync(db, RegistryUseCompletionState.Key, ct).ConfigureAwait(false))?.Unread ?? 0;

    private static List<string> GivenUpNames(RegistryUseCompletionState state)
        => [.. state.Templates.GivenUp.Values, .. state.Methodologies.GivenUp.Values, .. state.Libraries.GivenUp.Values];

    private static string Names(List<string> names)
        => string.Join("; ", names.Take(MaxRetries)) + (names.Count > MaxRetries ? "; ..." : string.Empty);

    /// <summary>The version as an administrator knows it - code and version - and why it could not be read.</summary>
    private async Task<string> DescribeAsync(bool template, int id, Exception reason, CancellationToken ct)
    {
        var name = template
            ? await db.TemplateVersions.AsNoTracking().Where(v => v.Id == id)
                .Join(db.Templates, v => v.TemplateId, t => t.Id, (v, t) => t.Code + " " + v.Version)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false)
            : await db.MethodologyVersions.AsNoTracking().Where(v => v.Id == id)
                .Join(db.Methodologies, v => v.MethodologyId, m => m.Id, (v, m) => m.Code + " " + v.Version)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var text = $"{reason.GetType().Name}: {reason.Message}".ReplaceLineEndings(" ");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(template ? "template" : "methodology")} {name} (id {id}) - {(text.Length > ReasonLength ? text[..ReasonLength] + "..." : text)}");
    }
}
