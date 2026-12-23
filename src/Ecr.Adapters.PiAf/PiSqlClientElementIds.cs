using System.Collections.Concurrent;
using System.Data;
using System.Data.Odbc;
using System.Globalization;
using Ecr.Application.Integration;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ all1217-pi-data-flow: read by AF element ID (AF names are not unique). Element templates are resolved with ONE
/// query per run (<c>e.ID IN (?,…)</c>, <c>UniqueIdentifier</c> parameters, in chunks of
/// <see cref="ElementIdChunk"/>); the values query filters on <c>e.ID = ?</c> instead of <c>e.Name = ?</c>. Without an ID — by name, as before.
/// </summary>
/// <remarks>
/// ⚠ The change is deliberately local (element resolution) so as not to overlap with the shape of the values queries (pi-read-arch).
/// An overridden values text without <c>e.Name = ?</c> is not rewritten — then the read goes entirely by name (and an
/// ambiguous name still fails with <c>AmbiguousName</c>), rather than "template by ID + values by name".
/// </remarks>
public sealed partial class PiSqlClientDataSource : IElementIdPrimingSource
{
    /// <summary>Ceiling of parameters of a single templates-by-ID query.</summary>
    public const int ElementIdChunk = 500;

    /// <summary>Element templates by ID: <c>{ids}</c> — list of <c>?</c>; columns <c>ElementId</c>, <c>Template</c>.</summary>
    public const string DefaultTemplatesByIdQuery = """
        SELECT e.ID AS ElementId, e.Template AS Template
        FROM [Master].[Element].[Element] e
        WHERE e.ID IN ({ids})
        """;

    /// <summary>Override key of <see cref="DefaultTemplatesByIdQuery"/>.</summary>
    public const string TemplatesByIdQueryKey = "PiSqlClient:TemplatesByIdQuery";

    /// <summary>Element filter in the default values query.</summary>
    private const string NameFilter = "e.Name = ?";

    /// <summary>Element template by (source, ID); <c>null</c> — no element with such an ID.</summary>
    private readonly ConcurrentDictionary<(int SourceId, string ElementId), string?> templatesById = new();

    /// <inheritdoc />
    public async Task PrimeElementIdsAsync(int dataSourceId, IReadOnlyCollection<string> elementIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(elementIds);

        var missing = elementIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && !templatesById.ContainsKey((dataSourceId, id)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw Unavailable($"Джерело {dataSourceId} не існує або вимкнене.", dataSourceId);

        await WithConnectionAsync(source, connection => PrimeAsync(connection, source.Id, source.Code, missing, ct), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Chunks of the ID list of size <paramref name="size"/>.</summary>
    internal static IEnumerable<IReadOnlyList<string>> Chunks(IReadOnlyList<string> ids, int size = ElementIdChunk)
    {
        for (var i = 0; i < ids.Count; i += size)
        {
            yield return [.. ids.Skip(i).Take(size)];
        }
    }

    /// <summary>Text and parameters of the templates query for one chunk of IDs.</summary>
    internal (string Text, IReadOnlyList<OdbcParameter> Parameters) TemplatesByIdCommand(string dataSourceCode, IReadOnlyList<string> ids)
        => (Query(dataSourceCode, TemplatesByIdQueryKey, DefaultTemplatesByIdQuery)
                .Replace("{ids}", string.Join(", ", ids.Select(_ => "?")), StringComparison.Ordinal),
            [.. ids.Select(ElementIdParameter)]);

    /// <summary>
    /// ID from the element address <c>name{ID}</c> (<see cref="PiSqlClientDataSource.ElementAddresses"/>, element list);
    /// <c>null</c> — address without an ID.
    /// </summary>
    /// <param name="element">Part of the path before <c>|</c>.</param>
    internal static string? ElementIdOf(string element)
    {
        var open = element.LastIndexOf('{');
        return open > 0 && element.EndsWith('}') && element.Length - open > 2 ? element[(open + 1)..^1] : null;
    }

    /// <summary>Element ID of the request: explicit (<see cref="WindowRequest.ElementId"/>), otherwise — from the address <c>name{ID}|attribute</c>.</summary>
    /// <param name="elementId">Explicit ID.</param>
    /// <param name="sourcePath">Path.</param>
    internal static string? RequestElementId(string? elementId, string sourcePath)
    {
        if (!string.IsNullOrWhiteSpace(elementId))
        {
            return elementId;
        }

        var separator = sourcePath.LastIndexOf('|');
        return separator > 0 ? ElementIdOf(sourcePath[..separator]) : null;
    }

    /// <summary>
    /// Text and parameter of the element for a query with a single <c>e.Name = ?</c>: with an ID and a name filter in the text — <c>e.ID = ?</c> and
    /// GUID; otherwise — the text unchanged and the name.
    /// </summary>
    /// <param name="text">Filled-in query text.</param>
    /// <param name="element">Element name.</param>
    /// <param name="elementId">ID; <c>null</c> — by name.</param>
    internal static (string Text, OdbcParameter Element) ElementFilterCommand(string text, string element, string? elementId)
        => ByIdValueText(text, elementId) is { } byId
            ? (byId, ElementIdParameter(elementId!))
            : (text, new OdbcParameter("element", OdbcType.NVarChar) { Value = element });

    /// <summary>Element ID parameter: GUID — <c>UniqueIdentifier</c>, otherwise — text.</summary>
    internal static OdbcParameter ElementIdParameter(string elementId)
        => Guid.TryParse(elementId, out var guid)
            ? new OdbcParameter("element", OdbcType.UniqueIdentifier) { Value = guid }
            : new OdbcParameter("element", OdbcType.NVarChar) { Value = elementId };

    /// <summary>
    /// Values text with an ID filter: <c>e.Name = ?</c> → <c>e.ID = ?</c>; <c>null</c> — there is no name filter in the text
    /// (overridden query) or no ID is set: then the read goes entirely by name.
    /// </summary>
    internal static string? ByIdValueText(string text, string? elementId)
        => elementId is not null && text.Contains(NameFilter, StringComparison.Ordinal)
            ? text.Replace(NameFilter, "e.ID = ?", StringComparison.Ordinal)
            : null;

    /// <summary>Template by ID from the run cache; not prepared — one query for this ID. No element — path refusal.</summary>
    private async Task<string> TemplateByIdAsync(
        OdbcConnection connection, Domain.Entities.External.DataSource source, string elementId, string sourcePath, CancellationToken ct)
        => RequireTemplate(await TemplateLookupByIdAsync(connection, source, elementId, ct).ConfigureAwait(false), source.Code, sourcePath);

    /// <summary>Template by ID without refusal: found / none (ID is unique — no ambiguity).</summary>
    private async Task<TemplateLookup> TemplateLookupByIdAsync(
        OdbcConnection connection, Domain.Entities.External.DataSource source, string elementId, CancellationToken ct)
    {
        if (!templatesById.TryGetValue((source.Id, elementId), out var template))
        {
            await PrimeAsync(connection, source.Id, source.Code, [elementId], ct).ConfigureAwait(false);
            templatesById.TryGetValue((source.Id, elementId), out template);
        }

        return template is null ? TemplateLookup.Missing : TemplateLookup.Found(template);
    }

    /// <summary>Templates of all IDs from the addresses <c>name{ID}|attribute</c> — in one query (chunks ≤ 500) before reading the paths.</summary>
    private Task<bool> PrimePathsAsync(
        OdbcConnection connection, Domain.Entities.External.DataSource source, IEnumerable<string> paths, CancellationToken ct)
    {
        var ids = paths
            .Select(p => RequestElementId(null, p))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => !templatesById.ContainsKey((source.Id, id)))
            .ToList();
        return ids.Count == 0 ? Task.FromResult(true) : PrimeAsync(connection, source.Id, source.Code, ids, ct);
    }

    private async Task<bool> PrimeAsync(
        OdbcConnection connection, int sourceId, string sourceCode, IReadOnlyList<string> ids, CancellationToken ct)
    {
        foreach (var chunk in Chunks(ids))
        {
            var (text, parameters) = TemplatesByIdCommand(sourceCode, chunk);
            using var command = NewCommand(connection);
            command.CommandText = text;
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(parameter);
            }

            using var reader = await RetryAsync(
                () => ExecuteAsync(command, CommandBehavior.Default, ct),
                IsTransientOdbcFailure,
                ct).ConfigureAwait(false);

            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadRowAsync(ct).ConfigureAwait(false))
            {
                var id = Convert.ToString(reader["ElementId"], CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(id) && chunk.FirstOrDefault(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase)) is { } key)
                {
                    templatesById[(sourceId, key)] = reader["Template"] as string;
                    found.Add(key);
                }
            }

            // Not found — "no element" (path refusal on read), rather than a repeated query for every page.
            foreach (var id in chunk.Where(c => !found.Contains(c)))
            {
                templatesById[(sourceId, id)] = null;
            }
        }

        return true;
    }
}
