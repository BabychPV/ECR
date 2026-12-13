// src/Ecr.Application/Integration/RegistrySync/RegistrySyncRows.cs
using Ecr.Application.Ports;
using Ecr.Application.Sources;

namespace Ecr.Application.Integration.RegistrySync;

/// <summary>
/// PI-FLOW-C2 (AC-7, AC-8): рядки Element/wide (вʼюха чи запит за шаблоном) → елементи знімка синку довідника, з ключем
/// зіставлення <c>SourceEntity.KeyAttribute</c> або <c>ID</c>.
/// </summary>
/// <remarks>
/// ⛔ Рядок без ключа чи з дублем ключа не зіставляється: він відкидається з рядком відмови, а знімок стає неповним —
/// про «зниклі» записи прогін не судить (D-187), і один поганий рядок не валить прогону.
/// </remarks>
public static class RegistrySyncRows
{
    /// <summary>Ключ відмови «у рядку немає значення атрибута ключа».</summary>
    public const string KeyMissingKey = "err.ECR-INT-0422.sourceRowKeyMissing";

    /// <summary>
    /// ✎ fx-low-followups-1312 (огляд #1104 LOW, D-212 (7)): шлях рядка вʼюхи / запиту за шаблоном — ІМʼЯ елемента. PI SQL Client
    /// адресує елемент іменем (<c>WHERE e.Name = ?</c>), повного шляху AF рядок не несе; а перепривʼязка перествореного елемента
    /// (новий ID на тому самому шляху) потребує шляху — інакше <c>ExternalPath = null</c> робить її недоступною. Однакове імʼя в
    /// двох кандидатів планувальник не перепривʼязує (подія «неприв'язаний»), як і для шляху AF.
    /// </summary>
    /// <param name="rows">Рядки вʼюхи чи запиту за шаблоном.</param>
    /// <param name="complete">Чи повний перелік рядків.</param>
    /// <param name="keyAttribute">Атрибут ключа; <c>null</c> — <c>ID</c>.</param>
    /// <returns>Елементи, повнота знімка і відмови.</returns>
    public static (List<RegistrySyncSourceElement> Elements, bool Complete, List<string> Rejections) SnapshotOfViewRows(
        IEnumerable<SourceRow> rows, bool complete, string? keyAttribute)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return Snapshot(rows.Select(r => (r, string.IsNullOrWhiteSpace(r.Name) ? null : r.Name)), complete, keyAttribute);
    }

    /// <summary>Елементи знімка з рядків.</summary>
    /// <param name="rows">Рядки зі шляхом елемента (<c>null</c> — джерело шляху не дає).</param>
    /// <param name="complete">Чи повний перелік рядків (без стелі, кожен з <c>ID</c>).</param>
    /// <param name="keyAttribute">Атрибут ключа; <c>null</c> — <c>ID</c>.</param>
    /// <returns>Елементи, повнота знімка і відмови.</returns>
    public static (List<RegistrySyncSourceElement> Elements, bool Complete, List<string> Rejections) Snapshot(
        IEnumerable<(SourceRow Row, string? Path)> rows, bool complete, string? keyAttribute)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var elements = new Dictionary<string, RegistrySyncSourceElement>(StringComparer.OrdinalIgnoreCase);
        var rejections = new List<string>();
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (row, path) in rows)
        {
            var key = SourceRowKeys.KeyOf(row, keyAttribute);
            if (key is null)
            {
                complete = false;
                rejections.Add(
                    $"element={row.Id ?? "—"}; name={row.Name ?? "—"}; keyAttribute={keyAttribute ?? "ID"}; "
                    + $"error={IExternalDataSource.QueryRefusedCode}; messageKey={KeyMissingKey}");
                continue;
            }

            var name = row.Name ?? key;
            var (fitted, rejection) = RegistrySyncElementLimits.Fit(new SourceElement(key, name, path, name));
            if (rejection is not null)
            {
                rejections.Add(rejection);
            }

            if (fitted is null)
            {
                complete = false;
                continue;
            }

            if (!elements.TryAdd(fitted.ExternalId, new RegistrySyncSourceElement(fitted.ExternalId, fitted.Path, row.Values, row.Name)))
            {
                // Огляд #1104 (LOW): дубль ключа відкидається не мовчки — рядок відмови з ключем і обома ID.
                complete = false;
                var first = ids.GetValueOrDefault(fitted.ExternalId, "—");
                rejections.Add(SourceRowKeys.RejectionOf(
                    new SourceKeyDuplicate(elements[fitted.ExternalId].ExternalId, [first, row.Id ?? "—"]), keyAttribute ?? "ID"));
                continue;
            }

            ids[fitted.ExternalId] = row.Id ?? "—";
        }

        return ([.. elements.Values], complete, rejections);
    }
}
