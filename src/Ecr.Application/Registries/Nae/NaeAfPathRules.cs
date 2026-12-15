// src/Ecr.Application/Registries/Nae/NaeAfPathRules.cs
namespace Ecr.Application.Registries.Nae;

/// <summary>
/// Як імпорт дерева НАЕ з AF читає шлях елемента (no-hardcode-sources AC-5): корінь за замовчуванням і сегменти шляху, що
/// лише групують (регіон, суша/море, «повітря»), а не є майданчиком.
/// </summary>
/// <remarks>
/// ⛔ Людина 14.12: імена елементів AF замовника — дані, не код. Обидва ключі задає майданчик:
/// <list type="bullet">
/// <item><see cref="DefaultRootKey"/> — шлях елемента AF із деревом обладнання; порожньо — корінь мусить прийти в запиті.</item>
/// <item><see cref="SkipSegmentsKey"/> — через кому, без урахування регістру; <c>{region}</c> і <c>{area}</c> підставляються
/// значеннями атрибутів елемента (напр. <c>{region}_AIR</c>). Порожньо — <c>{region},{area}</c>.</item>
/// </list>
/// </remarks>
/// <param name="DefaultRoot">Корінь за замовчуванням; <c>null</c> — немає.</param>
/// <param name="SkipSegments">Шаблони сегментів, що пропускаються на початку відносного шляху.</param>
public sealed record NaeAfPathRules(string? DefaultRoot, IReadOnlyList<string> SkipSegments)
{
    /// <summary>Ключ: корінь дерева обладнання в AF.</summary>
    public const string DefaultRootKey = "Nae:AfTree:DefaultRoot";

    /// <summary>Ключ: сегменти шляху, що лише групують.</summary>
    public const string SkipSegmentsKey = "Nae:AfTree:SkipSegments";

    /// <summary>Підстановка регіону.</summary>
    public const string RegionToken = "{region}";

    /// <summary>Підстановка суші/моря.</summary>
    public const string AreaToken = "{area}";

    /// <summary>Без налаштувань: кореня немає, пропускаються лише сегменти з ім'ям регіону й суші/моря.</summary>
    public static NaeAfPathRules Default { get; } = new(null, [RegionToken, AreaToken]);

    /// <summary>З рядків конфігурації; порожнє — <see cref="Default"/>.</summary>
    /// <param name="read">Читач значення за ключем.</param>
    public static NaeAfPathRules From(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var root = read(DefaultRootKey)?.Trim();
        var skips = (read(SkipSegmentsKey) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new NaeAfPathRules(
            string.IsNullOrEmpty(root) ? null : root,
            skips.Length > 0 ? skips : Default.SkipSegments);
    }

    /// <summary>Сегменти (у верхньому регістрі), які пропускаються для елемента цього регіону й суші/моря.</summary>
    /// <param name="region">Регіон (верхній регістр).</param>
    /// <param name="area">Суша/море (верхній регістр) або <see cref="NaeAfTreeBuilder.NoArea"/>.</param>
    public HashSet<string> Skips(string region, string area)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pattern in SkipSegments)
        {
            result.Add(NaeAfTreeBuilder.Upper(pattern
                .Replace(RegionToken, region, StringComparison.OrdinalIgnoreCase)
                .Replace(AreaToken, area, StringComparison.OrdinalIgnoreCase)));
        }

        return result;
    }
}
