// src/Ecr.Worker/WorkerSharedDefaults.cs

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;

namespace Ecr.Worker;

/// <summary>
/// F429: the shipped settings of the recalculation. They have one source, <c>appsettings.json</c> of the Api, built into this program: both
/// processes run the same recalculation code, and a value written in one file only is a difference nobody sees.
/// </summary>
internal static class WorkerSharedDefaults
{
    /// <summary>Name of the built-in copy of <c>src/Ecr.Api/appsettings.json</c>.</summary>
    internal const string ResourceName = "Ecr.Worker.shared-defaults.json";

    /// <summary>Sections the recalculation reads in this process.</summary>
    internal static readonly IReadOnlyList<string> Sections = ["Jobs:Recalculation", "Recalculation", "Calculations", "Collection"];

    /// <summary>Keys of these sections that belong to one process: which of the two takes the recalculations is a setting of the Api.</summary>
    internal static readonly IReadOnlyList<string> OfTheApiOnly = ["Jobs:Recalculation:Executor"];

    /// <summary>The settings as a configuration source.</summary>
    /// <returns>The source; it belongs below all others.</returns>
    /// <exception cref="InvalidOperationException">The program was built without the file.</exception>
    internal static IConfigurationSource Source() => new MemoryConfigurationSource { InitialData = Read() };

    /// <summary>The shipped values, by key.</summary>
    /// <returns>Keys that have a value.</returns>
    internal static IReadOnlyDictionary<string, string?> Read()
    {
        using var stream = typeof(WorkerSharedDefaults).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"{ResourceName} is missing in {typeof(WorkerSharedDefaults).Assembly.GetName().Name}.");
        using var shipped = (ConfigurationRoot)new ConfigurationBuilder().AddJsonStream(stream).Build();
        return Sections
            .SelectMany(section => shipped.GetSection(section).AsEnumerable())
            .Where(pair => pair.Value is not null && !OfTheApiOnly.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }
}
