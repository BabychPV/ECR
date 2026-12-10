// src/Ecr.Application/Sources/SourceRowKeys.cs
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Application.Sources;

/// <summary>
/// PI-FLOW-C2 (AC-8): ключ зіставлення рядка вʼюхи / запиту за шаблоном — значення атрибута бізнес-ключа
/// (<c>SourceEntity.KeyAttribute</c>) замість <c>ID</c> AF.
/// </summary>
/// <remarks>
/// ⛔ <c>e.ID</c> ненадійний (після переїзду сервера 14 з 15 елементів отримали новий суфікс): синк за ним бачив би
/// «усі зникли + усі нові». Рядок без значення ключа не зіставити — він пропускається і названий, а знімок стає
/// неповним (про зникнення не судять, D-187); падіння прогону через один рядок — ні.
/// </remarks>
public static class SourceRowKeys
{
    /// <summary>Ключ рядка: значення атрибута ключа або, без нього, <c>ID</c>; <c>null</c> — ключа немає.</summary>
    /// <param name="row">Рядок.</param>
    /// <param name="keyAttribute">Атрибут ключа; <c>null</c> — <c>ID</c>.</param>
    public static string? KeyOf(SourceRow row, string? keyAttribute)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (keyAttribute is null)
        {
            return string.IsNullOrWhiteSpace(row.Id) ? null : row.Id.Trim();
        }

        foreach (var (name, value) in row.Values)
        {
            if (string.Equals(name, keyAttribute, StringComparison.OrdinalIgnoreCase))
            {
                return Text(value);
            }
        }

        return null;
    }

    /// <summary>Ключ відмови «одне значення атрибута ключа в кількох рядках / подіях».</summary>
    public const string KeyDuplicateKey = "err.ECR-INT-0422.sourceRowKeyDuplicate";

    /// <summary>
    /// Події з <c>EventId</c> = значення атрибута ключа; подія без нього відкидається й рахується. Посилання
    /// <c>ParentId</c> на події цієї ж відповіді переводяться на їхні нові ключі.
    /// </summary>
    /// <remarks>
    /// ⛔ Огляд #1104 (MED-1): кілька подій AF (різні <c>ID</c>) з одним значенням ключа відкидаються ВСІ — інакше
    /// планувальник мовчки брав би першу, а наступного прогону інша перехоплювала б її зв'язок. Відкинуті рахуються в
    /// <c>Skipped</c> (читання неповне — про зниклі прогін не судить) і названі в <c>Duplicates</c>.
    /// </remarks>
    /// <param name="read">Прочитані події.</param>
    /// <param name="keyAttribute">Атрибут ключа; <c>null</c> — без змін.</param>
    /// <returns>Події з новими ключами, кількість відкинутих і дублі ключа.</returns>
    public static (SourceEventResult Result, int Skipped, IReadOnlyList<SourceKeyDuplicate> Duplicates) RekeyEvents(
        SourceEventResult read, string? keyAttribute)
    {
        ArgumentNullException.ThrowIfNull(read);

        if (keyAttribute is null)
        {
            return (read, 0, []);
        }

        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ev in read.Events)
        {
            if (KeyOf(ev, keyAttribute) is { } key)
            {
                keys.TryAdd(ev.EventId, key);
            }
        }

        var duplicates = keys
            .GroupBy(k => k.Value, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => new SourceKeyDuplicate(g.Key, [.. g.Select(k => k.Key).Order(StringComparer.Ordinal)]))
            .OrderBy(d => d.Key, StringComparer.Ordinal)
            .ToList();
        foreach (var id in duplicates.SelectMany(d => d.SourceIds))
        {
            keys.Remove(id);
        }

        var events = read.Events
            .Where(e => keys.ContainsKey(e.EventId))
            .Select(e => e with
            {
                EventId = keys[e.EventId],
                ParentId = e.ParentId is { } parent && keys.TryGetValue(parent, out var parentKey) ? parentKey : e.ParentId,
            })
            .ToList();

        return (read with { Events = events }, read.Events.Count - events.Count, duplicates);
    }

    /// <summary>Рядок відмови «дубль ключа»: ключ, атрибут і всі <c>ID</c> AF, що його ділять.</summary>
    /// <param name="duplicate">Дубль.</param>
    /// <param name="keyAttribute">Атрибут ключа.</param>
    public static string RejectionOf(SourceKeyDuplicate duplicate, string keyAttribute)
    {
        ArgumentNullException.ThrowIfNull(duplicate);

        return $"key={duplicate.Key}; ids={string.Join(",", duplicate.SourceIds)}; keyAttribute={keyAttribute}; "
               + $"error={IExternalDataSource.QueryRefusedCode}; messageKey={KeyDuplicateKey}";
    }

    /// <summary>Значення атрибута ключа події: спершу атрибут самої події, далі — первинного елемента.</summary>
    private static string? KeyOf(SourceEvent ev, string keyAttribute)
    {
        var attribute = ev.Attributes
            .Where(a => string.Equals(a.Name, keyAttribute, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Scope)
            .FirstOrDefault();

        return attribute is null ? null : Text((object?)attribute.ValueString ?? attribute.ValueNumeric);
    }

    /// <summary>Текст ключа: число — інваріантно, порожнє — <c>null</c>.</summary>
    private static string? Text(object? value)
    {
        var text = value switch
        {
            null or DBNull => null,
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };

        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}

/// <summary>Одне значення атрибута ключа в кількох рядках / подіях джерела (огляд #1104, MED-1).</summary>
/// <param name="Key">Значення ключа.</param>
/// <param name="SourceIds"><c>ID</c> AF рядків / подій, що його ділять.</param>
public sealed record SourceKeyDuplicate(string Key, IReadOnlyList<string> SourceIds);
