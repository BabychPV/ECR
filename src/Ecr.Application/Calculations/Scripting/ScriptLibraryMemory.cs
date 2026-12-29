using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>
/// The libraries that one pass over many scripts has loaded, each once, and what the last compiled script reached. Lives as long as the
/// pass: a library published later is not seen.
/// </summary>
public sealed class ScriptLibraryMemory
{
    private readonly Dictionary<string, Methodology?> _libraries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, MethodologyScript?> _scripts = [];
    private readonly HashSet<string> _reached = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The first library, deepest first, that cannot be used by the last compiled script, and why; <c>null</c> - none.</summary>
    internal (string Library, ScriptDiagnostic Diagnostic)? Fault { get; set; }

    /// <summary>The last compiled script gives the same on both days: every library it reached has the same version on them.</summary>
    /// <param name="day">The day it was compiled for.</param>
    /// <param name="other">Another day.</param>
    internal bool SameOn(DateOnly day, DateOnly other)
        => _reached.All(name => _libraries[name] is not { } library || library.VersionOn(day)?.Id == library.VersionOn(other)?.Id);

    internal void Begin()
    {
        _reached.Clear();
        Fault = null;
    }

    internal async Task<Methodology?> LibraryAsync(string name, IMethodologyDraftStore drafts, CancellationToken ct)
    {
        _reached.Add(name);
        if (!_libraries.TryGetValue(name, out var library))
        {
            library = await drafts.FindByCodeAsync(name, ct).ConfigureAwait(false);
            _libraries[name] = library;
        }

        return library;
    }

    internal async Task<MethodologyScript?> ScriptAsync(int versionId, IMethodologyStore methodologies, CancellationToken ct)
    {
        if (!_scripts.TryGetValue(versionId, out var script))
        {
            script = await methodologies.GetScriptAsync(versionId, ct).ConfigureAwait(false);
            _scripts[versionId] = script;
        }

        return script;
    }
}
