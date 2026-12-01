// src/Ecr.Domain/ValueObjects/TableRowExclusion.cs
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ecr.Domain.ValueObjects;

/// <summary>
/// ✎ R3 row-active-condition F2 (DESIGN §10.2 п.1, AC-1): правило таблиці версії шаблону «рядок не рахується, коли
/// &lt;колонка статусу&gt; не має одного зі значень, при яких рядок РАХУЄТЬСЯ» (Q1: зберігаються значення «рахується»).
/// </summary>
/// <remarks>
/// <para>
/// Зберігається у версії шаблону (<c>cfg.TableDef.RowExclusionJson</c>) і змінюється лише в чернетці: зміна — нова версія і
/// штатна міграція документів, погоджені періоди не перераховуються тихо (B79, AC-4).
/// </para>
/// <para>
/// Колонка — за КОДОМ у межах своєї таблиці (код колонки — ідентичність, <c>ChangeClassifier.IdentityFields</c>): клон версії
/// переносить правило без перев'язування Id. Значення — Id записів довідника колонки (глобальні, не версійні).
/// </para>
/// </remarks>
/// <param name="StatusColumnCode">Код колонки статусу (Lookup) цієї таблиці.</param>
/// <param name="CountedEntryIds">Записи довідника, при яких рядок рахується (непорожньо).</param>
/// <param name="EmptyIsExcluded">Порожній статус — рядок не рахується (D-425: так).</param>
/// <param name="StatusRequired">
/// AC-6 (P-1129-STATUSREQ): колонка статусу обов'язкова (Block для подання) у рядку з введеними даними; формульні/підсумкові
/// рядки — виняток. Наявні версії отримують <c>false</c> (AC-7: обов'язковість — лише новою версією).
/// </param>
public sealed record TableRowExclusion(
    [property: JsonPropertyName("statusColumn")] string StatusColumnCode,
    [property: JsonPropertyName("counted")] IReadOnlyList<long> CountedEntryIds,
    [property: JsonPropertyName("emptyExcluded")] bool EmptyIsExcluded = true,
    [property: JsonPropertyName("statusRequired")] bool StatusRequired = false)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>Канонічний JSON (впорядковані значення без дублів) — той самий стан дає той самий текст (аудит, клон).</summary>
    public string ToJson()
        => JsonSerializer.Serialize(this with { CountedEntryIds = [.. CountedEntryIds.Distinct().Order()] }, Options);

    /// <summary>Розбір збереженого тексту; непридатний JSON (рука в базі) — <c>null</c> (правила немає), показ і розрахунок не падають.</summary>
    /// <param name="json">Текст <c>RowExclusionJson</c>.</param>
    public static TableRowExclusion? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TableRowExclusion>(json, Options) is { StatusColumnCode.Length: > 0, CountedEntryIds: not null } rule
                ? rule
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Чи рахується рядок за значенням статусу (Id запису довідника як текст; <c>null</c> — порожньо).</summary>
    /// <param name="statusText">Текст значення комірки статусу.</param>
    /// <returns><c>null</c> — рахується; інакше — причина (<c>true</c> — порожньо, <c>false</c> — не той статус).</returns>
    public bool? ExcludedBecauseEmpty(string? statusText)
    {
        if (string.IsNullOrWhiteSpace(statusText))
        {
            return EmptyIsExcluded ? true : null;
        }

        return long.TryParse(statusText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id)
               && CountedEntryIds.Contains(id)
            ? null
            : false;
    }
}
