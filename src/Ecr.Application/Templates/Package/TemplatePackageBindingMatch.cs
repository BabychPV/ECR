// src/Ecr.Application/Templates/Package/TemplatePackageBindingMatch.cs
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ecr.Application.Templates.Package;

/// <summary>
/// Предикат прив'язки розрахунку в пакеті (D-588): ключі-колонки (<c>ColumnDefId</c> рядком) ↔ шлях
/// <c>АРКУШ/ТАБЛИЦЯ/КОЛОНКА</c>.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Той самий зміст, що <c>TemplateVersionStore.RemapMatchJson</c> у клонуванні версії (D-13): <c>MatchJson</c> —
/// плаский об'єкт, ключі якого <c>MethodologyRuleMatcher</c> зіставляє з <c>ColumnDefId</c> колонок ТІЄЇ версії, на якій живе
/// документ. Id вихідної бази в цільовій не значить нічого, тож числові ключі їдуть шляхом і повертаються Id колонок
/// нової чернетки. Нечислові ключі лишаються як є (зіставлення з ними й так нічого не дає, а змінювати їх немає підстав).
/// </para>
/// <para>
/// ⛔ Fail-closed в обидва боки: ключ, який не розв'язується (числовий без колонки у версії, шлях без колонки в пакеті,
/// число в пакеті — Id чужої бази), НЕ прибирається — це розширило б прив'язку на всі рядки. Результат — <c>null</c> і
/// назва ключа: експорт прив'язку пропускає з попередженням, імпорт — блокує.
/// </para>
/// <para>
/// ⚠ Шлях однозначний: код (<c>EcrCode.Pattern</c>) не містить <c>/</c>. Нечисловий ключ бази з <c>/</c> імпорт прочитав
/// би як шлях — тож експорт такий предикат теж не вивантажує (неоднозначний).
/// </para>
/// </remarks>
public static class TemplatePackageBindingMatch
{
    /// <summary>Роздільник частин шляху колонки.</summary>
    public const char Separator = '/';

    /// <summary>Шлях колонки: <c>АРКУШ/ТАБЛИЦЯ/КОЛОНКА</c>.</summary>
    /// <param name="column">Колонка за кодами.</param>
    public static string Path(TemplatePackageColumnRefDto column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return string.Join(Separator, column.Sheet, column.Table, column.Column);
    }

    /// <summary>Розбирає шлях; <c>null</c> — не шлях із трьох непорожніх частин.</summary>
    /// <param name="key">Ключ предиката.</param>
    public static TemplatePackageColumnRefDto? ParsePath(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var parts = key.Split(Separator);
        return parts.Length == 3 && parts.All(p => p.Length > 0) ? new TemplatePackageColumnRefDto(parts[0], parts[1], parts[2]) : null;
    }

    /// <summary>Експорт: числові ключі → шляхи колонок версії.</summary>
    /// <param name="matchJson">Предикат у базі.</param>
    /// <param name="pathOf">Шлях колонки версії за Id; <c>null</c> — колонки у версії немає.</param>
    /// <param name="unresolved">Ключ, що не розв'язався (чи неоднозначний).</param>
    /// <returns>Предикат пакета; <c>null</c> — є нерозв'язаний ключ.</returns>
    public static string? ToPackage(string matchJson, Func<int, string?> pathOf, out string? unresolved)
    {
        ArgumentNullException.ThrowIfNull(pathOf);
        return Rewrite(
            matchJson,
            key => TryColumnId(key, out _) || key.Contains(Separator, StringComparison.Ordinal),
            key => TryColumnId(key, out var id) ? pathOf(id) : null,
            out unresolved);
    }

    /// <summary>Імпорт: шляхи → Id колонок нової чернетки; число в пакеті — нерозв'язаний ключ.</summary>
    /// <param name="match">Предикат пакета.</param>
    /// <param name="idOf">Id колонки за шляхом; <c>null</c> — колонки немає.</param>
    /// <param name="unresolved">Ключ, що не розв'язався.</param>
    /// <returns>Предикат для бази; <c>null</c> — є нерозв'язаний ключ.</returns>
    public static string? FromPackage(string match, Func<TemplatePackageColumnRefDto, int?> idOf, out string? unresolved)
    {
        ArgumentNullException.ThrowIfNull(idOf);
        return Rewrite(
            match,
            key => TryColumnId(key, out _) || key.Contains(Separator, StringComparison.Ordinal),
            key => ParsePath(key) is { } path && idOf(path) is { } id ? id.ToString(CultureInfo.InvariantCulture) : null,
            out unresolved);
    }

    // ⚠ Той самий розбір числового ключа, що в `TemplateVersionStore.RemapMatchJson` (NumberStyles.Integer).
    private static bool TryColumnId(string key, out int id)
        => int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);

    private static string? Rewrite(string json, Func<string, bool> isColumnKey, Func<string, string?> map, out string? unresolved)
    {
        unresolved = null;
        JsonObject? source;
        try
        {
            source = JsonNode.Parse(json) as JsonObject;

            // ⚠ Дубль ключа JsonObject виявляє ліниво — тут, а не на записі.
            _ = source?.Count;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Не JSON-об'єкт — переписувати нічого; валідність предиката перевіряє викликач (CalculationBindingRules).
            return json;
        }

        if (source is null || !source.Any(p => isColumnKey(p.Key)))
        {
            return json;
        }

        var result = new JsonObject();
        foreach (var (key, value) in source)
        {
            var newKey = key;
            if (isColumnKey(key))
            {
                if (map(key) is not { } mapped || result.ContainsKey(mapped))
                {
                    unresolved = key;
                    return null;
                }

                newKey = mapped;
            }
            else if (result.ContainsKey(newKey))
            {
                unresolved = key;
                return null;
            }

            result[newKey] = value?.DeepClone();
        }

        return result.ToJsonString();
    }
}
