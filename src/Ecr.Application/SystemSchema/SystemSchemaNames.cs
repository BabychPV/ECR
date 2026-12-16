// src/Ecr.Application/SystemSchema/SystemSchemaNames.cs
using System.Text.Json;

namespace Ecr.Application.SystemSchema;

/// <summary>
/// ✎ no-hardcode (людина 14.12: «надалі ми не маємо мати хардкоду»): фіксовані імена структур, які система СТВОРЮЄ сама
/// (коди полів довідників складу газу й факелів, коди таблиць дозволу AIR, код вбудованого профілю імпорту, ключ дерева НАЕ),
/// — дані, а не код: вбудований ресурс <c>system-schema.json</c> (ключ — роль імені, значення — код). Читається один раз.
/// </summary>
public static class SystemSchemaNames
{
    private const string ResourceName = "Ecr.Application.SystemSchema.system-schema.json";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Names = new(Load);

    /// <summary>Усі імена: ключ → код.</summary>
    public static IReadOnlyDictionary<string, string> All => Names.Value;

    /// <summary>Код за ключем.</summary>
    /// <param name="key">Ключ (роль імені, наприклад <c>gas.case.streamField</c>).</param>
    /// <exception cref="InvalidOperationException">Ключа немає в ресурсі.</exception>
    public static string Get(string key)
        => Names.Value.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"No system schema name «{key}» in {ResourceName}.");

    private static Dictionary<string, string> Load()
    {
        using var stream = typeof(SystemSchemaNames).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
               ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is empty.");
    }
}
