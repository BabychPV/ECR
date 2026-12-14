using System.Text;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.MethodologyScriptMigration.Cli;

/// <summary>
/// ✎ integ-ms-builders-script-2: <c>old-errors</c> — чому СТАРИЙ рушій формул не дав значення на випадках <c>cases.json</c>
/// (той самий формат, що й <c>parity-cases</c>): на рядок — помилка кроку (код виходу, код помилки, скільки виходів), відсутні
/// аргументи й перші невдалі кроки трейсу з виразом. <c>parity-cases</c> бачить лише «stepError є/немає»; без тексту причини
/// не відрізнити «оракул не вміє цього рядка» від дефекту тексту. Нічого не пише в базу (версія має бути <c>Engine = Formulas</c>).
/// </summary>
public static class OldEngineErrorsCommand
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Виконує команду.</summary>
    /// <param name="args">Аргументи.</param>
    /// <param name="output">Вивід.</param>
    /// <param name="error">Помилки.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        string? connection = null, input = null, outPath = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--connection" when i + 1 < args.Length: connection = args[++i]; break;
                case "--in" when i + 1 < args.Length: input = args[++i]; break;
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                default:
                    await error.WriteLineAsync($"Невідомий або неповний параметр: {args[i]}").ConfigureAwait(false);
                    return MigrationCli.UsageOrEnvironment;
            }
        }

        if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(outPath) || !File.Exists(input))
        {
            await error.WriteLineAsync("old-errors потребує: --connection <копія>, --in <cases.json>, --out <errors.json>").ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        var cases = JsonSerializer.Deserialize<ReferenceParityCommand.ReferenceCases>(await File.ReadAllTextAsync(input, new UTF8Encoding(false), ct).ConfigureAwait(false), Web)
                    ?? throw new InvalidOperationException("Порожній cases.json.");
        await using var provider = ParityHost.Build(connection);
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IMethodologyStore>();
        var modules = scope.ServiceProvider.GetServices<ICalculationModule>().ToList();
        var period = new PeriodKey(cases.PeriodKey);
        var rows = new List<object>();
        foreach (var version in cases.Versions)
        {
            ct.ThrowIfCancellationRequested();
            var methodology = await store.FindByVersionAsync(version.VersionId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Версії {version.VersionId} немає.");
            var v = methodology.Versions.Single(x => x.Id == version.VersionId);
            var descriptor = new MethodologyDescriptor(methodology.Id, v.Id, methodology.Code, v.Version, v.Level, v.NumericMode,
                v.CalendarMode, TraceLevel.Full, MethodologyEngine.Formulas);
            var module = modules.First(m => m.CanHandle(descriptor));
            var context = await module.PrepareAsync(descriptor, cases.DocumentId, period, new RegistrySnapshotCache(registryAsOfUtc: null), ct).ConfigureAwait(false);
            foreach (var c in version.Cases)
            {
                var arguments = c.Arguments.Select(a => new CalculationArgument(a.ArgumentCode, a.Value, a.ValueString, null, a.EntryId)).ToList();
                try
                {
                    var o = await module.ExecuteAsync(context, new CalculationInput(descriptor, cases.DocumentId, 0, period, c.Key, arguments), ct).ConfigureAwait(false);
                    if (o.StepError is null && o.MissingArguments is not { Count: > 0 })
                    {
                        continue;
                    }

                    rows.Add(new
                    {
                        version.MethodologyCode, version.Version, c.Key, o.StepError, o.MissingArguments,
                        values = o.Values.Count,
                        failedSteps = o.Trace.Where(t => t.TraceJson is not null).Take(3)
                            .Select(t => new { t.StepCode, t.Expression, trace = t.TraceJson!.Length > 400 ? t.TraceJson[..400] : t.TraceJson }),
                    });
                }
                catch (Ecr.Domain.Abstractions.DomainException ex)
                {
                    rows.Add(new { version.MethodologyCode, version.Version, c.Key, exception = ex.ErrorCode + ": " + ex.Message });
                }
            }
        }

        await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(rows, Web) + "\n", new UTF8Encoding(false), ct).ConfigureAwait(false);
        await output.WriteLineAsync($"old-errors: рядків з помилкою старого рушія {rows.Count}").ConfigureAwait(false);
        return 0;
    }
}
