using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Workflow;

/// <summary>
/// Замикання таблиць застарілості для методологій-скриптів (MS, план §13.1, §13.9): які ще таблиці, окрім
/// власних таблиць аркуша, можуть зробити число методології аркуша застарілим.
/// </summary>
/// <remarks>
/// ⛔ Методологія-скрипт читає не лише власну таблицю: <c>table T = …</c> дає їй чужу таблицю, а колонка
/// <c>Calculated</c> — результат іншої методології, чий вхід лежить у ще одній таблиці. Правка в будь-якій з них
/// робить число методології-читача застарілим так само, як правка власної таблиці. Рахується разом із замиканням
/// за графом формул шаблону (<c>SubmitSheetHandler.FreshnessTablesAsync</c>) — це лише додаток до нього.
/// </remarks>
public static class ScriptFreshnessScope
{
    /// <summary>
    /// Додає в <paramref name="scope"/> таблиці, які читають скрипти методологій аркуша, і таблиці виходів
    /// методологій-джерел результатів (транзитивно).
    /// </summary>
    /// <param name="store">Порт читань рушія скриптів; <c>null</c> — нічого не додається.</param>
    /// <param name="snapshot">Структура версії шаблону документа: код таблиці → її Id.</param>
    /// <param name="scope">Таблиці замикання; доповнюється на місці.</param>
    /// <param name="boundMethodologyIds">Методології, прив'язані до таблиць аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Methodologies whose results they read, directly or not, and the tables those write to.</returns>
    public static async Task<(IReadOnlyCollection<int> Methodologies, IReadOnlyCollection<int> Tables)> ExtendAsync(
        IScriptRuntimeStore? store,
        TemplateVersionSnapshot snapshot,
        ISet<int> scope,
        IReadOnlyCollection<int> boundMethodologyIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(boundMethodologyIds);

        if (store is null || boundMethodologyIds.Count == 0)
        {
            return ([], []);
        }

        var closure = await store.GetSourceClosureAsync(boundMethodologyIds, ct).ConfigureAwait(false);
        var readCodes = await store.GetReadTableCodesAsync(closure, ct).ConfigureAwait(false);

        // Таблиці виходів джерел — там лежать входи джерел; для самих методологій аркуша вони вже в `scope`.
        var boundTables = closure.Count > boundMethodologyIds.Count
            ? await store.GetBoundTableDefIdsAsync(closure, ct).ConfigureAwait(false)
            : [];

        if (readCodes.Count == 0 && boundTables.Count == 0)
        {
            return ([], []);
        }

        AddTables(snapshot, scope, readCodes, boundTables);
        return ([.. closure.Except(boundMethodologyIds)], boundTables);
    }

    /// <summary>What each methodology of a closure reads and writes: for many sheets in as many commands as for one.</summary>
    /// <param name="Sources">Methodology -> the ones whose results it reads.</param>
    /// <param name="Codes">Methodology -> codes of the tables it reads.</param>
    /// <param name="Tables">Methodology -> tables it writes to.</param>
    internal sealed record Reads(ILookup<int, int> Sources, ILookup<int, string> Codes, ILookup<int, int> Tables);

    /// <summary>Reads them for a closure over the sources.</summary>
    /// <param name="store">Port.</param>
    /// <param name="closure">Methodologies, with all they read the results of.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<Reads> ReadsOfAsync(IScriptRuntimeStore store, IReadOnlyCollection<int> closure, CancellationToken ct)
        => new(
            (await store.GetDependencyEdgesAsync(ct).ConfigureAwait(false)).ToLookup(e => e.FromMethodologyId, e => e.ToMethodologyId),
            (await store.GetReadTablesOfEachAsync(closure, ct).ConfigureAwait(false)).ToLookup(r => r.MethodologyId, r => r.TableCode),
            (await store.GetBoundTablesOfEachAsync(closure, ct).ConfigureAwait(false)).ToLookup(b => b.MethodologyId, b => b.TableDefId));

    /// <summary>As <see cref="ExtendAsync"/>, from what is read already.</summary>
    /// <param name="reads">What the methodologies read and write.</param>
    /// <param name="snapshot">Structure.</param>
    /// <param name="scope">Tables; added to in place.</param>
    /// <param name="boundMethodologyIds">Methodologies of the sheet.</param>
    internal static void Extend(Reads reads, TemplateVersionSnapshot snapshot, ISet<int> scope, IReadOnlyCollection<int> boundMethodologyIds)
    {
        var closure = new HashSet<int>(boundMethodologyIds);
        var pending = new Queue<int>(closure);
        while (pending.TryDequeue(out var id))
        {
            foreach (var source in reads.Sources[id].Where(closure.Add))
            {
                pending.Enqueue(source);
            }
        }

        AddTables(
            snapshot, scope, closure.SelectMany(m => reads.Codes[m]),
            closure.Count > boundMethodologyIds.Count ? closure.SelectMany(m => reads.Tables[m]).ToHashSet() : []);
    }

    private static void AddTables(
        TemplateVersionSnapshot snapshot, ISet<int> scope, IEnumerable<string> readCodes, IReadOnlyCollection<int> boundTables)
    {
        var codes = new HashSet<string>(readCodes, StringComparer.OrdinalIgnoreCase);
        foreach (var table in snapshot.Sheets.SelectMany(s => s.Tables).Where(t => !t.IsDeleted))
        {
            if (codes.Contains(table.Code) || boundTables.Contains(table.Id))
            {
                scope.Add(table.Id);
            }
        }
    }
}
