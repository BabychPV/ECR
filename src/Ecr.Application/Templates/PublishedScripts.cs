// src/Ecr.Application/Templates/PublishedScripts.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Scripting;

namespace Ecr.Application.Templates;

/// <summary>A published script and the version it belongs to.</summary>
/// <param name="Version">Methodology version.</param>
/// <param name="Script">Script.</param>
public sealed record PublishedScript(MethodologyVersionInfo Version, CompiledScript Script);

/// <summary>
/// The published scripts that can name a table: in force today or published for a later day. One choice for the publication of a template
/// (<see cref="TemplateOutputConnector"/>) and for the list of results in the column form (<see cref="GetTableResultsHandler"/>), so the
/// form never offers a result the publication would not connect.
/// </summary>
public static class PublishedScripts
{
    /// <summary>Reads the texts with one command and compiles only the scripts whose text has one of the table codes.</summary>
    /// <param name="versions">Published and withdrawn versions (<see cref="ITemplateConnectionStore.ListMethodologyVersionsAsync"/>).</param>
    /// <param name="tableCodes">Codes of the tables asked about.</param>
    /// <param name="methodologies">Texts of the scripts.</param>
    /// <param name="clock">Clock.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<PublishedScript>> ReadAsync(
        IReadOnlyList<MethodologyVersionInfo> versions,
        IReadOnlyCollection<string> tableCodes,
        IMethodologyStore methodologies,
        IClock clock,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(tableCodes);
        ArgumentNullException.ThrowIfNull(methodologies);
        ArgumentNullException.ThrowIfNull(clock);

        var today = DateOnly.FromDateTime(clock.UtcNow);
        var current = versions
            .GroupBy(v => v.MethodologyId)
            .SelectMany(g => g.Where(v => v.EffectiveFrom > today).Cast<MethodologyVersionInfo?>().Append(InForce(g, today)))
            .OfType<MethodologyVersionInfo>()
            .Where(v => v is { Status: TemplateVersionStatus.Published, Engine: MethodologyEngine.Script })
            .ToList();
        if (tableCodes.Count == 0 || current.Count == 0)
        {
            return [];
        }

        var texts = await methodologies.GetScriptsAsync([.. current.Select(v => v.VersionId)], ct).ConfigureAwait(false);
        var result = new List<PublishedScript>();
        foreach (var version in current)
        {
            // Tables and outputs do not need the libraries: an import that is not resolved is a diagnostic, the script is still built.
            if (texts.TryGetValue(version.VersionId, out var text)
                && tableCodes.Any(code => text.Text.Contains(code, StringComparison.OrdinalIgnoreCase))
                && ScriptCompiler.Compile(
                        text.Text,
                        new ScriptCompileOptions(
                            text.NumericMode, IsLibrary: false, IsModuleLevel: version.Level == CalculationLevel.Module))
                    .Script is { } script)
            {
                result.Add(new PublishedScript(version, script));
            }
        }

        return result;
    }

    /// <summary>The choice of <see cref="Methodology.VersionOn"/> without the entity.</summary>
    /// <param name="versions">Versions of one methodology.</param>
    /// <param name="on">Day.</param>
    public static MethodologyVersionInfo? InForce(IEnumerable<MethodologyVersionInfo> versions, DateOnly on)
        => versions
            .Where(v => v.EffectiveFrom <= on)
            .MaxBy(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.VersionId), MethodologyVersionKey.Currency);
}
