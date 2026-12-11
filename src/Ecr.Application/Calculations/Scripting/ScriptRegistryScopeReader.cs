// src/Ecr.Application/Calculations/Scripting/ScriptRegistryScopeReader.cs
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>
/// MS × B179: обсяги читання довідників за періодом для тексту скрипта (граф залежностей, інфраструктура не бачить
/// компілятор скриптів). Лише компіляція й аналіз — без бази.
/// </summary>
public static class ScriptRegistryScopeReader
{
    /// <summary>Обсяг кожного довідника скрипта; не компілюється → порожньо (викликач бере <see cref="PeriodScope.All"/>).</summary>
    /// <param name="scriptText">Текст скрипта версії.</param>
    /// <param name="numericMode">Числовий режим версії.</param>
    /// <param name="isLibrary">Методологія — бібліотека.</param>
    /// <param name="isModuleLevel">Версія рівня <c>Module</c>.</param>
    public static IReadOnlyDictionary<string, PeriodScope> Read(string scriptText, NumericMode numericMode, bool isLibrary, bool isModuleLevel)
    {
        ArgumentNullException.ThrowIfNull(scriptText);

        return Facts(scriptText, numericMode, isLibrary, isModuleLevel).Scopes;
    }

    private sealed record ScriptFacts(
        IReadOnlyDictionary<string, PeriodScope> Scopes, IReadOnlyList<string> SourceTemplates, IReadOnlyList<string> ReferenceStreams);

    /// <summary>Скільки розборів тримати; понад — кеш скидається цілком.</summary>
    internal const int MaxFacts = 1024;

    private static readonly Ecr.Application.Common.BoundedCache<(string Text, NumericMode Mode, bool IsLibrary, bool IsModuleLevel), ScriptFacts> Known = new(MaxFacts);

    /// <summary>Скільки розборів лежить у кеші (для тестів межі).</summary>
    internal static int KnownCount => Known.Count;

    /// <summary>b25: факти — за ТЕКСТОМ і режимом (той самий текст — той самий розбір): нова ревізія графа скриптів не компілює.</summary>
    private static ScriptFacts Facts(string scriptText, NumericMode numericMode, bool isLibrary, bool isModuleLevel)
    {
        var key = (scriptText, numericMode, isLibrary, isModuleLevel);
        if (Known.TryGetValue(key, out var facts))
        {
            return facts;
        }

        // ⚠ Семантичні діагностики скрипт не скасовують (він будується «як є»): обсяги потрібні й тоді; лише
        // синтаксична відмова (Script == null) лишає читання без обсягу.
        var compilation = ScriptCompiler.Compile(scriptText, new ScriptCompileOptions(numericMode, isLibrary, IsModuleLevel: isModuleLevel));
        facts = compilation.Script is { } script
            ? new ScriptFacts(ScriptRegistryScopes.Collect(script), script.SourceTemplates, script.ReferenceStreams)
            : new ScriptFacts(new Dictionary<string, PeriodScope>(), [], []);
        Known.Set(key, facts);
        return facts;
    }

    /// <summary>
    /// ✎ hse400-direct-ref P2: коди шаблонів-джерел, які скрипт читає напряму (<c>DOCVALUE("…", …)</c>, літерал першого
    /// аргументу — <c>CompiledScript.SourceTemplates</c>); не компілюється → порожньо.
    /// </summary>
    /// <param name="scriptText">Текст скрипта версії.</param>
    /// <param name="numericMode">Числовий режим версії.</param>
    /// <param name="isLibrary">Методологія — бібліотека.</param>
    /// <param name="isModuleLevel">Версія рівня <c>Module</c>.</param>
    public static IReadOnlyList<string> SourceTemplates(string scriptText, NumericMode numericMode, bool isLibrary, bool isModuleLevel)
    {
        ArgumentNullException.ThrowIfNull(scriptText);
        return Facts(scriptText, numericMode, isLibrary, isModuleLevel).SourceTemplates;
    }

    /// <summary>
    /// ✎ calc-pi-2b (item 7): коди довідкових потоків, які скрипт читає (<c>STREAMVALUE("…", …)</c>, літерал першого аргументу —
    /// <c>CompiledScript.ReferenceStreams</c>); не компілюється → порожньо.
    /// </summary>
    /// <param name="scriptText">Текст скрипта версії.</param>
    /// <param name="numericMode">Числовий режим версії.</param>
    /// <param name="isLibrary">Методологія — бібліотека.</param>
    /// <param name="isModuleLevel">Версія рівня <c>Module</c>.</param>
    public static IReadOnlyList<string> ReferenceStreams(string scriptText, NumericMode numericMode, bool isLibrary, bool isModuleLevel)
    {
        ArgumentNullException.ThrowIfNull(scriptText);
        return Facts(scriptText, numericMode, isLibrary, isModuleLevel).ReferenceStreams;
    }
}
