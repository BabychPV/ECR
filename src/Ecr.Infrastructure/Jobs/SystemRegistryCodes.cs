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

    /// <summary>Код для створення довідника з роллю.</summary>
    /// <param name="configuration">Налаштування.</param>
    /// <param name="role">Роль.</param>
    /// <exception cref="InvalidOperationException">Коду в налаштуваннях немає.</exception>
    public static string For(IConfiguration configuration, string role)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[$"{Section}:{role}"] is { Length: > 0 } code
            ? code
            : throw new InvalidOperationException($"Немає коду системного довідника «{Section}:{role}» у налаштуваннях.");
    }
}
