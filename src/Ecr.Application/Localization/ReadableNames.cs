// src/Ecr.Application/Localization/ReadableNames.cs
using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Localization;

/// <summary>
/// Names for the numbers in the parameters of a message (<see cref="MessageNames.NameOf"/>), for one reader: a project, documents, a source
/// entity, a data source, and the kind of the periods. Only for a refusal or the reason of a failed job; each kind of thing costs one read, however many there are.
/// </summary>
/// <remarks>
/// A name is given only to somebody who may see the thing. Without it the sentence keeps the number, the same as for a thing that does not
/// exist. A failed read gives no name either: the refusal itself is what the person needs.
/// </remarks>
/// <param name="store">Names by number.</param>
/// <param name="access">Access decisions.</param>
public sealed class ReadableNames(IThingNameStore store, IAccessDecisionService access)
{
    private const string More = " …";

    /// <summary>Names for the parameters, for a user.</summary>
    /// <param name="userId">Reader.</param>
    /// <param name="parameters">Parameters of the message.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyDictionary<string, string>> OfAsync(
        int userId, IReadOnlyDictionary<string, string> parameters, string language, CancellationToken ct)
        => await OfAsync(await access.BuildProfileAsync(userId, ct).ConfigureAwait(false), parameters, language, ct).ConfigureAwait(false);

    /// <summary>Names for the parameters: parameter of the name to its text; empty when there is nothing to name.</summary>
    /// <param name="profile">Reader.</param>
    /// <param name="parameters">Parameters of the message.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyDictionary<string, string>> OfAsync(
        AccessProfile profile, IReadOnlyDictionary<string, string> parameters, string language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(parameters);

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var project = Number(parameters, "projectId") is { } p && profile.LevelFor(ResourceKind.Project, p) >= GrantLevel.Read ? p : (int?)null;
            if (project is { } projectId)
            {
                Put(MessageNames.ProjectName, (await store.ProjectAsync(projectId, ct).ConfigureAwait(false))?.Get(language));

                // Many documents at once: only for whoever sees them all, one of them cannot be left out for one reader.
                if (parameters.TryGetValue("documentIds", out var list)
                    && (profile.AdministersAll || (profile.SeesDocumentsOf(projectId) && !DocumentSheetVisibility.HasRestrictions(profile))))
                {
                    Put(MessageNames.DocumentKeys, await DocumentsAsync(list, projectId, ct).ConfigureAwait(false));
                }
            }

            long? document = null;
            if (parameters.TryGetValue("documentId", out var one)
                && long.TryParse(one, NumberStyles.None, CultureInfo.InvariantCulture, out var documentId)
                && (await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false)).IsAllowed)
            {
                document = documentId;
                Put(MessageNames.DocumentKey, (await store.DocumentsAsync([documentId], null, ct).ConfigureAwait(false)).GetValueOrDefault(documentId));
            }

            // The number of a period is a month, a quarter or a period of the project's own; the kind tells which.
            if (parameters.ContainsKey(UiStringResolver.PeriodKeyParameter) && !parameters.ContainsKey(UiStringResolver.PeriodKindDetail)
                && (document is not null || project is not null))
            {
                Put(UiStringResolver.PeriodKindDetail, (await store.PeriodKindAsync(project, document, ct).ConfigureAwait(false))?.ToString());
            }

            if (PermissionCheck.IsGranted(profile, ListSourceEntitiesHandler.ViewPermission)
                || PermissionCheck.IsGranted(profile, ListSourceEntitiesHandler.Permission))
            {
                if (Number(parameters, "sourceEntityId") is { } entityId)
                {
                    Put(MessageNames.SourceEntityName, await store.SourceEntityAsync(entityId, ct).ConfigureAwait(false));
                }

                if (Number(parameters, "dataSourceId") is { } sourceId)
                {
                    Put(MessageNames.DataSourceName, (await store.DataSourceAsync(sourceId, ct).ConfigureAwait(false))?.Get(language));
                }
            }

            void Put(string name, string? text)
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    names[name] = text;
                }
            }
        }
#pragma warning disable CA1031 // The name is an addition to a message that must be read in any case.
        catch (Exception)
#pragma warning restore CA1031
        {
            // What was found before stays: a document that is gone does not take the name of its project along.
        }

        return names;
    }

    private static int? Number(IReadOnlyDictionary<string, string> parameters, string name)
        => parameters.TryGetValue(name, out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    /// <summary>The list made by <see cref="MessageNames.Listed"/>, with keys instead of numbers; the count of the others stays.</summary>
    private async Task<string> DocumentsAsync(string list, int projectId, CancellationToken ct)
    {
        var end = list.IndexOf(More, StringComparison.Ordinal);
        var ids = (end < 0 ? list : list[..end])
            .Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Where(id => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(id => long.Parse(id, NumberStyles.None, CultureInfo.InvariantCulture))
            .ToList();
        var keys = await store.DocumentsAsync(ids, projectId, ct).ConfigureAwait(false);
        return string.Join(", ", ids.Select(id => keys.GetValueOrDefault(id) ?? id.ToString(CultureInfo.InvariantCulture)))
               + (end < 0 ? string.Empty : list[end..]);
    }
}
