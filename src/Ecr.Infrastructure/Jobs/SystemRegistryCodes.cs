// src/Ecr.Infrastructure/Jobs/SystemRegistryCodes.cs
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR7–8 (людина 14.12): код системного довідника — дані. Знаходить довідник його системна роль
/// (<c>cfg.RegistryDef.SystemRole</c>); код із секції налаштувань <see cref="Section"/> (ключ — роль) — лише ім'я, з яким
/// провізія СТВОРЮЄ довідник, якого ще немає.
/// </summary>
public static class SystemRegistryCodes
{
    /// <summary>Секція налаштувань «роль → код для створення».</summary>
    public const string Section = "SystemRegistries";

    /// <summary>Повні ключі налаштувань за роллю (сторож <c>ConfigurationKeysTests</c> шукає читача кожного ключа дослівно).</summary>
    private static readonly Dictionary<string, string> Keys = new(StringComparer.Ordinal)
    {
        ["gas.stream"] = "SystemRegistries:gas.stream",
        ["gas.case"] = "SystemRegistries:gas.case",
        ["gas.composition"] = "SystemRegistries:gas.composition",
        ["gas.component"] = "SystemRegistries:gas.component",
        ["nae.tree"] = "SystemRegistries:nae.tree",
        ["air.region"] = "SystemRegistries:air.region",
        ["air.area"] = "SystemRegistries:air.area",
        ["air.substance"] = "SystemRegistries:air.substance",
        ["flare.location"] = "SystemRegistries:flare.location",
        ["flare.lpSourSplit"] = "SystemRegistries:flare.lpSourSplit",
        ["flare.toxGasStream"] = "SystemRegistries:flare.toxGasStream",
    };

    /// <summary>Ключ налаштувань для ролі.</summary>
    /// <param name="role">Роль.</param>
    public static string KeyFor(string role) => Keys.TryGetValue(role, out var key) ? key : $"{Section}:{role}";

    /// <summary>Код для створення довідника з роллю.</summary>
    /// <param name="configuration">Налаштування.</param>
    /// <param name="role">Роль.</param>
    /// <exception cref="InvalidOperationException">Коду в налаштуваннях немає.</exception>
    public static string For(IConfiguration configuration, string role)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[KeyFor(role)] is { Length: > 0 } code
            ? code
            : throw new InvalidOperationException($"Немає коду системного довідника «{KeyFor(role)}» у налаштуваннях.");
    }
}
