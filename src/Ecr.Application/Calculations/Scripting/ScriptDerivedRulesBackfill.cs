// src/Ecr.Application/Calculations/Scripting/ScriptDerivedRulesBackfill.cs
using Ecr.Application.Ports;
using Ecr.Scripting;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>
/// ✎ integ-ms-script-rules: одноразовий дозапис виведених правил (<see cref="ScriptDerivedRules"/>) версіям-скриптам,
/// опублікованим до виведення, — щоб живі версії отримали підказки, коди правил і застосовність без ручних кроків.
/// </summary>
/// <remarks>
/// Виконує застосунок на старті після сіду (як дозапис полів читання). Ідемпотентний: береться лише опублікована/застаріла
/// версія-скрипт без жодного правила й без позначки «умову не розпізнано»; правило людини (мігрована версія) має перевагу
/// й не чіпається. Версія, умову якої не розпізнано, лишається без правил (попередження, як і досі) з позначкою
/// <c>UnrecognizedCondition</c>. Збій однієї версії — у журнал, решта дозаписується; сам дозапис не кидає.
/// </remarks>
/// <param name="methodologies">Сховище методологій.</param>
/// <param name="materializer">Матеріалізатор (запис виведених правил тим самим кодом, що й публікація).</param>
/// <param name="uow">Одиниця роботи.</param>
/// <param name="logger">Журнал; <c>null</c> — без журналу.</param>
public sealed partial class ScriptDerivedRulesBackfill(
    IMethodologyStore methodologies,
    ScriptMaterializer materializer,
    IUnitOfWork uow,
    ILogger<ScriptDerivedRulesBackfill>? logger = null)
{
    /// <summary>Стеля версій за один старт.</summary>
    public const int MaxVersions = 5_000;

    /// <summary>Виконує дозапис.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки версій отримали виведені правила.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        IReadOnlyList<ScriptVersionSource> versions;
        try
        {
            versions = await methodologies.GetScriptVersionsWithoutRulesAsync(MaxVersions, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogFailed(logger, 0, ex.GetType().Name, ex.Message);
            }

            return 0;
        }

        var written = 0;
        foreach (var version in versions)
        {
            try
            {
                var compiled = ScriptCompiler
                    .Compile(version.ScriptText, new ScriptCompileOptions(version.NumericMode, version.IsLibrary))
                    .Script;
                if (compiled is null || compiled.Rows.Count == 0)
                {
                    continue;
                }

                var tables = new List<LiveTable>();
                foreach (var reference in compiled.Rows.SelectMany(r => r.Tables).DistinctBy(t => t.ToString()))
                {
                    tables.AddRange(await methodologies
                        .FindLiveTablesByCodeAsync(reference.TableCode, reference.TemplateCode, ct)
                        .ConfigureAwait(false));
                }

                // Без правил — позначка «умову не розпізнано» (MethodologyVersion.UnrecognizedCondition): теж зберегти, і
                // наступний старт версію вже не бере.
                var count = await materializer.ReplaceDerivedRulesAsync(version.VersionId, compiled, tables, ct).ConfigureAwait(false);
                await uow.SaveChangesAsync(ct).ConfigureAwait(false);
                if (count > 0)
                {
                    written++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (logger is not null)
                {
                    LogFailed(logger, version.VersionId, ex.GetType().Name, ex.Message);
                }
            }
        }

        if (logger is not null && versions.Count > 0)
        {
            LogDone(logger, versions.Count, written);
        }

        return written;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Виведені правила скриптів: версія {VersionId} не дозаписана ({Type}: {Message}).")]
    private static partial void LogFailed(ILogger logger, int versionId, string type, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Виведені правила скриптів: версій без правил {Versions}, дозаписано {Written}.")]
    private static partial void LogDone(ILogger logger, int versions, int written);
}
