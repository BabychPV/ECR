using System.Collections.Concurrent;
using System.Data;
using System.Data.Odbc;
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// ✎ all1217-pi-data-flow: читання за ID елемента AF (імена AF не унікальні). Шаблони елементів визначаються ОДНИМ
/// запитом на прогін (<c>e.ID IN (?,…)</c>, параметри <c>UniqueIdentifier</c>, частинами по
/// <see cref="ElementIdChunk"/>); запит значень фільтрує <c>e.ID = ?</c> замість <c>e.Name = ?</c>. Без ID — за іменем, як раніше.
/// </summary>
/// <remarks>
/// ⚠ Правка навмисно локальна (визначення елемента), щоб не перетинатися з формою запитів значень (pi-read-arch).
/// Перевизначений текст значень без <c>e.Name = ?</c> не переписується — тоді читання йде за іменем повністю (і
/// неоднозначне ім'я, як і раніше, відмовляє <c>AmbiguousName</c>), а не «шаблон за ID + значення за іменем».
/// </remarks>
public sealed partial class PiSqlClientDataSource : IElementIdPrimingSource
{
    /// <summary>Стеля параметрів одного запиту шаблонів за ID.</summary>
    public const int ElementIdChunk = 500;

    /// <summary>Шаблони елементів за ID: <c>{ids}</c> — перелік <c>?</c>; колонки <c>ElementId</c>, <c>Template</c>.</summary>
    public const string DefaultTemplatesByIdQuery = """
        SELECT e.ID AS ElementId, e.Template AS Template
        FROM [Master].[Element].[Element] e
        WHERE e.ID IN ({ids})
        """;

    /// <summary>Ключ перевизначення <see cref="DefaultTemplatesByIdQuery"/>.</summary>
    public const string TemplatesByIdQueryKey = "PiSqlClient:TemplatesByIdQuery";

    /// <summary>Фільтр елемента в типовому запиті значень.</summary>
    private const string NameFilter = "e.Name = ?";

    /// <summary>Шаблон елемента за (джерело, ID); <c>null</c> — елемента з таким ID немає.</summary>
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

    /// <summary>Частини переліку ID по <paramref name="size"/>.</summary>
    internal static IEnumerable<IReadOnlyList<string>> Chunks(IReadOnlyList<string> ids, int size = ElementIdChunk)
    {
        for (var i = 0; i < ids.Count; i += size)
        {
            yield return [.. ids.Skip(i).Take(size)];
        }
    }

    /// <summary>Текст і параметри запиту шаблонів однієї частини ID.</summary>
    internal (string Text, IReadOnlyList<OdbcParameter> Parameters) TemplatesByIdCommand(string dataSourceCode, IReadOnlyList<string> ids)
        => (Query(dataSourceCode, TemplatesByIdQueryKey, DefaultTemplatesByIdQuery)
                .Replace("{ids}", string.Join(", ", ids.Select(_ => "?")), StringComparison.Ordinal),
            [.. ids.Select(ElementIdParameter)]);

    /// <summary>
    /// ID з адреси елемента <c>ім'я{ID}</c> (<see cref="PiSqlClientDataSource.ElementAddresses"/>, перелік елементів);
    /// <c>null</c> — адреса без ID.
    /// </summary>
    /// <param name="element">Частина шляху до <c>|</c>.</param>
    internal static string? ElementIdOf(string element)
    {
        var open = element.LastIndexOf('{');
        return open > 0 && element.EndsWith('}') && element.Length - open > 2 ? element[(open + 1)..^1] : null;
    }

    /// <summary>ID елемента запиту: явний (<see cref="WindowRequest.ElementId"/>), інакше — з адреси <c>ім'я{ID}|атрибут</c>.</summary>
    /// <param name="elementId">Явний ID.</param>
    /// <param name="sourcePath">Шлях.</param>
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
    /// Текст і параметр елемента для запиту з одним <c>e.Name = ?</c>: з ID і фільтром за іменем у тексті — <c>e.ID = ?</c> і
    /// GUID; інакше — текст без змін і ім'я.
    /// </summary>
    /// <param name="text">Заповнений текст запиту.</param>
    /// <param name="element">Ім'я елемента.</param>
    /// <param name="elementId">ID; <c>null</c> — за іменем.</param>
    internal static (string Text, OdbcParameter Element) ElementFilterCommand(string text, string element, string? elementId)
        => ByIdValueText(text, elementId) is { } byId
            ? (byId, ElementIdParameter(elementId!))
            : (text, new OdbcParameter("element", OdbcType.NVarChar) { Value = element });

    /// <summary>Параметр ID елемента: GUID — <c>UniqueIdentifier</c>, інше — текст.</summary>
    internal static OdbcParameter ElementIdParameter(string elementId)
        => Guid.TryParse(elementId, out var guid)
            ? new OdbcParameter("element", OdbcType.UniqueIdentifier) { Value = guid }
            : new OdbcParameter("element", OdbcType.NVarChar) { Value = elementId };

    /// <summary>
    /// Текст значень з фільтром за ID: <c>e.Name = ?</c> → <c>e.ID = ?</c>; <c>null</c> — фільтра за іменем у тексті немає
    /// (перевизначений запит) або ID не задано: тоді читання йде за іменем повністю.
    /// </summary>
    internal static string? ByIdValueText(string text, string? elementId)
        => elementId is not null && text.Contains(NameFilter, StringComparison.Ordinal)
            ? text.Replace(NameFilter, "e.ID = ?", StringComparison.Ordinal)
            : null;

    /// <summary>Шаблон за ID з кешу прогону; не підготовлено — один запит на цей ID. Немає елемента — відмова шляху.</summary>
    private async Task<string> TemplateByIdAsync(
        OdbcConnection connection, Domain.Entities.External.DataSource source, string elementId, string sourcePath, CancellationToken ct)
        => RequireTemplate(await TemplateLookupByIdAsync(connection, source, elementId, ct).ConfigureAwait(false), source.Code, sourcePath);

    /// <summary>Шаблон за ID без відмови: знайдено / немає (ID унікальний — неоднозначності не буває).</summary>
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

    /// <summary>Шаблони всіх ID з адрес <c>ім'я{ID}|атрибут</c> — одним запитом (частини ≤ 500) до читання шляхів.</summary>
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
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = Convert.ToString(reader["ElementId"], CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(id) && chunk.FirstOrDefault(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase)) is { } key)
                {
                    templatesById[(sourceId, key)] = reader["Template"] as string;
                    found.Add(key);
                }
            }

            // Не знайдені — «немає елемента» (відмова шляху при читанні), а не повторний запит на кожну сторінку.
            foreach (var id in chunk.Where(c => !found.Contains(c)))
            {
                templatesById[(sourceId, id)] = null;
            }
        }

        return true;
    }
}
