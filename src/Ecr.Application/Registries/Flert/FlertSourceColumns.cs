// src/Ecr.Application/Registries/Flert/FlertSourceColumns.cs
namespace Ecr.Application.Registries.Flert;

/// <summary>
/// Відповідність «колонка результату джерела складу → поле дзеркала / компонент» (no-hardcode-sources AC-3).
/// </summary>
/// <remarks>
/// ⛔ Людина 14.12: джерело складу газу — лише потік даних. Типова форма результату — колонки
/// <see cref="FlertCompositionSchema"/>; майданчик, у якого джерело називає колонки інакше чи має нові компоненти, задає це
/// налаштуванням, без коду:
/// <list type="bullet">
/// <item><see cref="ColumnRenamesKey"/> — <c>Колонка_джерела=Очікувана_колонка, …</c>: перейменування колонок результату
/// перед зіставленням (очікувана — одна з колонок типової форми).</item>
/// <item><see cref="ComponentColumnsKey"/> — <c>Колонка=КОД_КОМПОНЕНТА, Колонка2, …</c>: додаткові колонки компонентів
/// (без <c>=</c> — код компонента дорівнює імені колонки) або інший компонент для наявної колонки. Новий компонент
/// провізія додає в довідник компонентів сама.</item>
/// </list>
/// Порожні ключі — рівно типова форма (паритет із поведінкою до AC-3).
/// </remarks>
/// <param name="ComponentColumns">Колонки компонентів у порядку джерела → код компонента ECR.</param>
/// <param name="Renames">Ім'я колонки джерела → очікуване ім'я (без урахування регістру).</param>
public sealed record FlertSourceColumns(
    IReadOnlyList<(string Column, string Component)> ComponentColumns,
    IReadOnlyDictionary<string, string> Renames)
{
    /// <summary>Ключ: додаткові колонки компонентів (<c>Колонка=КОД, …</c>).</summary>
    public const string ComponentColumnsKey = "Flert:Sync:ComponentColumns";

    /// <summary>Ключ: перейменування колонок результату (<c>Колонка_джерела=Очікувана, …</c>).</summary>
    public const string ColumnRenamesKey = "Flert:Sync:ColumnRenames";

    /// <summary>Типова форма: колонки <see cref="FlertCompositionSchema"/>, без перейменувань.</summary>
    public static FlertSourceColumns Default { get; } = new(
        FlertCompositionSchema.ComponentColumns,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Коди компонентів у порядку першої появи.</summary>
    public IReadOnlyList<string> Components => [.. ComponentColumns.Select(c => c.Component).Distinct(StringComparer.Ordinal)];

    /// <summary>Усі колонки, які читає зіставлення: бракує хоч однієї — знімок не застосовується (дрейф схеми).</summary>
    public IReadOnlyList<string> MappedColumns =>
    [
        .. FlertCompositionSchema.StreamColumns, .. FlertCompositionSchema.CaseColumns, .. FlertCompositionSchema.PropertyColumns,
        .. ComponentColumns.Select(c => c.Column).Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>Очікуване ім'я колонки джерела після перейменувань.</summary>
    /// <param name="sourceColumn">Ім'я колонки в результаті запиту.</param>
    public string ExpectedName(string sourceColumn)
        => Renames.TryGetValue(sourceColumn, out var expected) ? expected : sourceColumn;

    /// <summary>Чи колонка — довша назва-дубль компонента, у якого є й колонка з ім'ям коду.</summary>
    /// <param name="column">Ім'я колонки.</param>
    public bool IsLongAlias(string column)
        => ComponentColumns.Any(c => string.Equals(c.Column, column, StringComparison.Ordinal)
                                     && !string.Equals(c.Component, column, StringComparison.Ordinal)
                                     && ComponentColumns.Any(o => string.Equals(o.Column, c.Component, StringComparison.Ordinal)));

    /// <summary>Типова форма з накладкою налаштувань; порожні ключі — <see cref="Default"/>.</summary>
    /// <param name="read">Читач значення за ключем (<c>IConfiguration</c> індексатор).</param>
    /// <exception cref="ArgumentException">Пара не читається або перейменування веде на невідому колонку.</exception>
    public static FlertSourceColumns From(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        var components = Default.ComponentColumns.ToList();
        foreach (var (column, code) in Pairs(read(ComponentColumnsKey), ComponentColumnsKey, valueOptional: true))
        {
            var component = code ?? column;
            var at = components.FindIndex(c => string.Equals(c.Column, column, StringComparison.OrdinalIgnoreCase));
            if (at >= 0)
            {
                components[at] = (components[at].Column, component);
            }
            else
            {
                components.Add((column, component));
            }
        }

        var shape = new FlertSourceColumns(components, Default.Renames);
        var known = new HashSet<string>(shape.MappedColumns.Concat(FlertCompositionSchema.KnownUnusedColumns), StringComparer.OrdinalIgnoreCase);
        var renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, expected) in Pairs(read(ColumnRenamesKey), ColumnRenamesKey, valueOptional: false))
        {
            if (!known.Contains(expected!))
            {
                throw new ArgumentException(
                    $"{ColumnRenamesKey}: «{source}={expected}» — колонки «{expected}» немає у формі результату джерела складу.");
            }

            renames[source] = expected!;
        }

        return components.Count == Default.ComponentColumns.Count && renames.Count == 0
               && components.SequenceEqual(Default.ComponentColumns)
            ? Default
            : new FlertSourceColumns(components, renames);
    }

    private static IEnumerable<(string Left, string? Right)> Pairs(string? value, string key, bool valueOptional)
    {
        foreach (var item in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cut = item.IndexOf('=', StringComparison.Ordinal);
            var left = (cut < 0 ? item : item[..cut]).Trim();
            var right = cut < 0 ? null : item[(cut + 1)..].Trim();
            if (!IsName(left) || (right is null ? !valueOptional : !IsName(right)))
            {
                throw new ArgumentException(
                    $"{key}: «{item}» не читається — очікується «Колонка=Ім'я»{(valueOptional ? " або «Колонка»" : string.Empty)} (літери, цифри, «_»).");
            }

            yield return (left, right);
        }
    }

    private static bool IsName(string text) => text.Length is > 0 and <= 128 && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
