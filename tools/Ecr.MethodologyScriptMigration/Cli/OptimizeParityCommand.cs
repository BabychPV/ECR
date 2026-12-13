using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application.Calculations.RowExclusion;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.Scripting.Optimization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.MethodologyScriptMigration.Cli;

/// <summary>
/// ✎ ms-script-optimize (AC-3): <c>optimize-parity</c> — доказ, що оптимізований текст рахує ТЕ САМЕ, що вихідний: обидва тексти
/// виконує рушій продукту (<see cref="ScriptCalculationModule"/>, <see cref="ScriptRowSelector"/>) на ОДНИХ входах, і результати
/// мають збігтися побітно (значення <c>decimal</c> з масштабом, одиниця, вид, речовина, відсутні аргументи, помилка виходу,
/// кроки трейсу, відхилення/виняток з текстом причини, вибір рядків).
/// </summary>
/// <remarks>
/// Входи: (a) усі рядки всіх екземплярів таблиць методології на копії (усі документи × місяці); (b) рядки-еталони тестового
/// документа ECR і синтетичні еталони з <c>--cases</c> (вивантажені раніше, ECR тут не читається); (c) ≥ N згенерованих рядків
/// на методологію: кожен літерал/запис довідника/значення колонки з даних, порожні, нулі, від'ємні, межові числа.
/// ⛔ Нічого не пише в базу: модулі лише повертають значення (як <c>ParityComparer</c>). Живі бази відмовляються за іменем.
/// </remarks>
public static class OptimizeParityCommand
{
    private static readonly string[] ForbiddenDatabases = ["ECR", "EcrLandUi", "FLERT", "EcrLegacyProd"];

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly decimal[] Boundary =
        [0m, 1m, -1m, 0.5m, -0.5m, 0.000001m, -0.000001m, 2m, 10m, 100m, 1000m, 1234567.891m, -1234567.891m, 1000000000m, 0.0000000001m, 99999999999m];

    /// <summary>Підсумок версії.</summary>
    internal sealed record VersionResult(
        string Code, string Version, int VersionId, string NumericMode, string Status, IReadOnlyDictionary<string, int> Rules,
        int Months, int RealRows, int CaseRows, int FuzzRows, int SelectionChecks, long ValuesCompared, int Mismatches,
        double OldMs, double NewMs, Coverage Coverage, IReadOnlyList<string> Samples);

    /// <summary>Покриття версії.</summary>
    internal sealed record Coverage(
        int MatchAtoms, int MatchAtomsHit, int Outputs, int OutputsWithValue, int OutputSubstancePairs, int RowsWithValues,
        int RowsRejected, int RowsStepError, int RowsMissingArguments, int RowsException, int SelectionIncluded, int SelectionNotMatched,
        int SelectionExcluded, int LiteralsInScript, int LiteralsFed, int EntriesFed);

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
        string? connection = null, outPath = null, methodology = null, textsOut = null, candidates = null;
        var cases = new List<string>();
        var fuzz = 1000;
        var seed = 20261208;
        var allVersions = false;
        var mutation = ScriptOptimizerMutation.None;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--connection" when i + 1 < args.Length: connection = args[++i]; break;
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                case "--methodology" when i + 1 < args.Length: methodology = args[++i]; break;
                case "--cases" when i + 1 < args.Length: cases.Add(args[++i]); break;
                case "--texts-out" when i + 1 < args.Length: textsOut = args[++i]; break;
                // ✎ integ-ms-builders-script: текст-кандидат (<тека>/<Код>/<Версія>.ecrs) замість виводу оптимізатора — той самий
                // доказ «текст бази = кандидат» (напр. текст збирача з entry() замість Id записів проти live-тексту на копії).
                case "--candidate" when i + 1 < args.Length: candidates = args[++i]; break;
                case "--fuzz" when i + 1 < args.Length: fuzz = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--seed" when i + 1 < args.Length: seed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--all-versions": allVersions = true; break;
                case "--mutate" when i + 1 < args.Length: mutation = Enum.Parse<ScriptOptimizerMutation>(args[++i], ignoreCase: true); break;
                default:
                    await error.WriteLineAsync($"Невідомий або неповний параметр: {args[i]}").ConfigureAwait(false);
                    return MigrationCli.UsageOrEnvironment;
            }
        }

        if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(outPath))
        {
            await error.WriteLineAsync(
                "optimize-parity потребує: --connection <копія> --out <report.json> [--methodology <код>] [--fuzz 1000] [--seed n] "
                + "[--cases ref-cases.json]… [--all-versions] [--texts-out <тека>] [--candidate <тека>] [--mutate WhereFactorDropsValue|ConstInlineAltersNumber|RepeatedExpressionIgnoresBranches]")
                .ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        var database = new SqlConnectionStringBuilder(connection).InitialCatalog;
        if (ForbiddenDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            await error.WriteLineAsync($"⛔ {database} — жива/еталонна база: доказ ганяється лише на копії (EcrLandB26A чи власна scratch).")
                .ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        var referenceCases = new List<ReferenceParityCommand.ReferenceVersion>();
        foreach (var path in cases)
        {
            var file = JsonSerializer.Deserialize<ReferenceParityCommand.ReferenceCases>(
                await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), WebJson);
            referenceCases.AddRange(file?.Versions ?? []);
        }

        var versions = (await OptimizeCommand.LoadAsync(connection, ct).ConfigureAwait(false))
            .Where(v => (allVersions || v.IsActive) && (methodology is null || string.Equals(v.Code, methodology, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        await using var provider = ParityHost.Build(connection);
        var meta = new Metadata(connection);
        var results = new List<VersionResult>();
        var mismatchTotal = 0;
        foreach (var v in versions)
        {
            ct.ThrowIfCancellationRequested();
            var optimized = ScriptOptimizer.Optimize(v.Text, OptimizeCommand.OptionsFor(v, mutation));
            var rules = optimized.Rewrites.GroupBy(r => r.Rule).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            if (candidates is not null)
            {
                var candidatePath = ScriptFiles.PathOf(candidates, v.Code, v.Version);
                if (!File.Exists(candidatePath))
                {
                    continue;
                }

                var candidateText = (await File.ReadAllTextAsync(candidatePath, ct).ConfigureAwait(false)).Replace("\r\n", "\n", StringComparison.Ordinal);
                var candidateResult = await CompareAsync(provider, meta, v, candidateText, new Dictionary<string, int>(StringComparer.Ordinal) { ["candidate"] = 1 },
                    referenceCases, fuzz, seed, ct).ConfigureAwait(false);
                mismatchTotal += candidateResult.Mismatches;
                results.Add(candidateResult);
                await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"{v.Code,-18} {v.Version,-8} {candidateResult.Status,-12} candidate: rows real {candidateResult.RealRows} cases {candidateResult.CaseRows} fuzz {candidateResult.FuzzRows} values {candidateResult.ValuesCompared} mism {candidateResult.Mismatches}"))
                    .ConfigureAwait(false);
                foreach (var s in candidateResult.Samples.Take(5))
                {
                    await output.WriteLineAsync("    " + s).ConfigureAwait(false);
                }

                continue;
            }

            if (textsOut is not null)
            {
                await File.WriteAllTextAsync(ScriptFiles.PathOf(textsOut, v.Code, v.Version).EnsureDirectory(), optimized.Text, new UTF8Encoding(false), ct)
                    .ConfigureAwait(false);
            }

            VersionResult result;
            if (!optimized.Changed)
            {
                result = Empty(v, rules, optimized.Refused is null ? "unchanged: no rewrite applies" : "unchanged: refused (" + optimized.Refused + ")");
            }
            else if (v.Kind == MethodologyKind.Library || v.Level != CalculationLevel.Configuration)
            {
                // Бібліотеку й рівень Module рушій цього доказу не виконує напряму: текст лишається вихідним.
                result = Empty(v, rules, "unchanged: " + (v.Kind == MethodologyKind.Library ? "library" : "level " + v.Level) + " not covered by the proof");
            }
            else
            {
                result = await CompareAsync(provider, meta, v, optimized.Text, rules, referenceCases, fuzz, seed, ct).ConfigureAwait(false);
            }

            mismatchTotal += result.Mismatches;
            results.Add(result);
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{v.Code,-18} {v.Version,-8} {result.Status,-12} months {result.Months,2} rows real {result.RealRows,5} cases {result.CaseRows,3} fuzz {result.FuzzRows,5} sel {result.SelectionChecks,6} values {result.ValuesCompared,8} mism {result.Mismatches,4}  old {result.OldMs,8:F1} ms new {result.NewMs,8:F1} ms"))
                .ConfigureAwait(false);
            foreach (var s in result.Samples.Take(5))
            {
                await output.WriteLineAsync("    " + s).ConfigureAwait(false);
            }
        }

        var compared = results.Where(r => r.Status is "equal" or "mismatch").ToList();
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"optimize-parity: версій {results.Count}, змінених і порівняних {compared.Count}, місяців×методологій {compared.Sum(r => r.Months)}, "
            + $"рядків {compared.Sum(r => r.RealRows + r.CaseRows + r.FuzzRows)}, значень {compared.Sum(r => r.ValuesCompared)}, розбіжностей {mismatchTotal}, "
            + $"час старий {compared.Sum(r => r.OldMs):F0} мс / новий {compared.Sum(r => r.NewMs):F0} мс")).ConfigureAwait(false);
        await File.WriteAllTextAsync(outPath.EnsureDirectory(), JsonSerializer.Serialize(new
        {
            format = "ecr-ms-optimize-parity", formatVersion = 1, database, fuzz, seed, mutation, versions = results,
            totals = new
            {
                compared = compared.Count,
                months = compared.Sum(r => r.Months),
                rows = compared.Sum(r => r.RealRows + r.CaseRows + r.FuzzRows),
                values = compared.Sum(r => r.ValuesCompared),
                mismatches = mismatchTotal,
                oldMs = compared.Sum(r => r.OldMs),
                newMs = compared.Sum(r => r.NewMs),
            },
        }, OptimizeCommand.Json) + "\n", new UTF8Encoding(false), ct).ConfigureAwait(false);

        // ⛔ Будь-яка розбіжність або жодного порівняння — не «гаразд».
        return mismatchTotal == 0 && compared.Count > 0 ? MigrationCli.Ok : MigrationCli.Failures;
    }

    private static VersionResult Empty(OptimizeCommand.ScriptVersion v, IReadOnlyDictionary<string, int> rules, string status)
        => new(v.Code, v.Version, v.VersionId, v.NumericMode.ToString(), status, rules, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            new Coverage(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), []);

    // ───── порівняння версії ─────

    private sealed class Tally
    {
        public long Values;
        public int Mismatches;
        public readonly List<string> Samples = [];
        public readonly HashSet<string> OutputsWithValue = new(StringComparer.Ordinal);
        public readonly HashSet<string> OutputSubstance = new(StringComparer.Ordinal);
        public int RowsWithValues, Rejected, StepError, Missing, Exception, Included, NotMatched, Excluded;
        public readonly HashSet<int> AtomsHit = [];

        public void Mismatch(string what)
        {
            Mismatches++;
            if (Samples.Count < 20)
            {
                Samples.Add(what);
            }
        }
    }

    private static async Task<VersionResult> CompareAsync(
        ServiceProvider provider, Metadata meta, OptimizeCommand.ScriptVersion v, string newText, IReadOnlyDictionary<string, int> rules,
        List<ReferenceParityCommand.ReferenceVersion> referenceCases, int fuzz, int seed, CancellationToken ct)
    {
        var compileOptions = new ScriptCompileOptions(v.NumericMode, IsLibrary: false);
        var oldScript = ScriptCompiler.Compile(v.RawText, compileOptions).Script!;
        var newScript = ScriptCompiler.Compile(newText, compileOptions).Script!;
        var descriptor = new MethodologyDescriptor(
            v.MethodologyId, v.VersionId, v.Code, v.Version, v.Level, v.NumericMode, v.CalendarMode, v.TraceLevel, MethodologyEngine.Script);
        var tally = new Tally();
        var atoms = MatchAtoms(oldScript).ToList();
        var tableCodes = oldScript.Rows.SelectMany(r => r.Tables).Select(t => t.TableCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var instances = await meta.InstancesAsync(tableCodes, ct).ConfigureAwait(false);

        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var module = services.GetRequiredService<ScriptCalculationModule>();
        var selector = services.GetRequiredService<ScriptRowSelector>();
        var inputBuilder = services.GetRequiredService<CalculationInputBuilder>();
        var registries = new RegistrySnapshotCache(registryAsOfUtc: null);

        var observed = new List<CalculationArgument>();
        var realRows = 0;
        var months = new HashSet<(long, int)>();
        var contexts = new Dictionary<(long, int), (CalculationBindingContext Old, CalculationBindingContext New)>();
        var executions = new List<(CalculationBindingContext Old, CalculationBindingContext New, CalculationInput Input)>();

        async Task<(CalculationBindingContext Old, CalculationBindingContext New)> ContextsAsync(long documentId, int periodKey)
        {
            if (!contexts.TryGetValue((documentId, periodKey), out var pair))
            {
                var period = new PeriodKey(periodKey);
                pair = (
                    await module.PrepareAsync(descriptor, documentId, period, registries, new ScriptPrepareOptions(v.RawText, AllowShadowLibraries: true), ct).ConfigureAwait(false),
                    await module.PrepareAsync(descriptor, documentId, period, registries, new ScriptPrepareOptions(newText, AllowShadowLibraries: true), ct).ConfigureAwait(false));
                contexts[(documentId, periodKey)] = pair;
            }

            return pair;
        }

        // (a) реальні рядки: кожен екземпляр таблиці методології на копії, кожен місяць.
        foreach (var instance in instances)
        {
            var (oldCtx, newCtx) = await ContextsAsync(instance.DocumentId, instance.PeriodKey).ConfigureAwait(false);
            var oldRuntime = (ScriptRuntime)oldCtx.ScriptRuntime!;
            var newRuntime = (ScriptRuntime)newCtx.ScriptRuntime!;
            var oldMatch = await selector.MatchAsync(oldCtx.Script!, instance.Id, oldRuntime.EntryIdText, ct).ConfigureAwait(false);
            var newMatch = await selector.MatchAsync(newCtx.Script!, instance.Id, newRuntime.EntryIdText, ct).ConfigureAwait(false);
            tally.Values++;
            var where = string.Create(CultureInfo.InvariantCulture, $"doc {instance.DocumentId} {instance.PeriodKey} ti {instance.Id}");
            CompareSelection(Selection(oldMatch), Selection(newMatch), where, tally);
            if (oldMatch.AllRowKeys is not { Count: > 0 } keys)
            {
                continue;
            }

            months.Add((instance.DocumentId, instance.PeriodKey));
            var inputs = await inputBuilder.BuildAsync(instance.Id, keys, new PeriodKey(instance.PeriodKey), descriptor, ct, oldMatch.Read)
                .ConfigureAwait(false);
            foreach (var input in inputs)
            {
                realRows++;
                observed.AddRange(input.Arguments);
                executions.Add((oldCtx, newCtx, input));
            }

            tally.Included += oldMatch.Matches.Count;
        }

        // Контекст для еталонів і синтетики: перший документ-місяць з даними (довідники, DOCVALUE, період), інакше Land 96 / 202601.
        var home = months.Count > 0 ? months.Min() : (96L, 202601);
        var (homeOld, homeNew) = await ContextsAsync(home.Item1, home.Item2).ConfigureAwait(false);

        // (b) еталони ECR і синтетичні еталони цієї методології.
        var caseRows = 0;
        foreach (var version in referenceCases.Where(r => string.Equals(r.MethodologyCode, v.Code, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var c in version.Cases)
            {
                var arguments = c.Arguments.Select(a => new CalculationArgument(a.ArgumentCode, a.Value, a.ValueString, null, a.EntryId)).ToList();
                observed.AddRange(arguments);
                executions.Add((homeOld, homeNew, new CalculationInput(descriptor, home.Item1, 0, new PeriodKey(home.Item2), "case:" + version.Version + ":" + c.Key, arguments)));
                caseRows++;
            }
        }

        // (c) згенеровані рядки.
        var pools = await meta.PoolsAsync(oldScript, v.Text, tableCodes, observed, ct).ConfigureAwait(false);
        var generated = Generate(pools, executions.Select(e => e.Input.Arguments).ToList(), fuzz, seed ^ v.VersionId);
        var oldRt = (ScriptRuntime)homeOld.ScriptRuntime!;
        var newRt = (ScriptRuntime)homeNew.ScriptRuntime!;
        var selectionChecks = 0;
        var fuzzIndex = 0;
        foreach (var arguments in generated)
        {
            fuzzIndex++;
            var rowKey = "fuzz" + fuzzIndex.ToString(CultureInfo.InvariantCulture);
            executions.Add((homeOld, homeNew, new CalculationInput(descriptor, home.Item1, 0, new PeriodKey(home.Item2), rowKey, arguments)));

            // Вибір рядків: та сама функція продукту, що в ScriptRowSelector, над текстами колонок синтетичного рядка.
            var texts = arguments
                .GroupBy(a => a.ArgumentCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => MethodologyRuleMatcher.Text(Cell(g.First())), StringComparer.OrdinalIgnoreCase);
            string? Column(string code) => texts.GetValueOrDefault(code);
            foreach (var table in tableCodes)
            {
                var oldClauses = ScriptRowActivity.ClausesFor(oldScript, table, null);
                var newClauses = ScriptRowActivity.ClausesFor(newScript, table, null);
                if (oldClauses.Count == 0 && newClauses.Count == 0)
                {
                    continue;
                }

                selectionChecks++;
                tally.Values++;
                var a = ScriptRowActivity.Classify(oldClauses, Column, oldRt.EntryIdText, rowKey);
                var b = newClauses.Count == 0 ? RowExclusionOutcome.NotMatched : ScriptRowActivity.Classify(newClauses, Column, newRt.EntryIdText, rowKey);
                var ka = ScriptRowActivity.ExcludedByKey(oldClauses, Column, oldRt.EntryIdText, rowKey);
                var kb = ScriptRowActivity.ExcludedByKey(newClauses, Column, newRt.EntryIdText, rowKey);
                if (a != b || ka != kb)
                {
                    tally.Mismatch($"selection {table} {rowKey}: old {a}/{ka} new {b}/{kb} [{string.Join("; ", texts.Select(p => p.Key + "=" + p.Value))}]");
                }

                switch (a)
                {
                    case RowExclusionOutcome.Included: tally.Included++; break;
                    case RowExclusionOutcome.NotMatched: tally.NotMatched++; break;
                    default: tally.Excluded++; break;
                }

                for (var i = 0; i < atoms.Count; i++)
                {
                    if (MatchEvaluator.Evaluate(atoms[i], Column, oldRt.EntryIdText))
                    {
                        tally.AtomsHit.Add(i);
                    }
                }
            }
        }

        // Виконання: старий і новий текст на ОДНОМУ вході; час — сума по проходах, менший із трьох.
        var oldOutcomes = new string[executions.Count];
        var newOutcomes = new string[executions.Count];
        double bestOld = double.MaxValue, bestNew = double.MaxValue;
        for (var pass = 0; pass < 3; pass++)
        {
            var oldWatch = new Stopwatch();
            var newWatch = new Stopwatch();
            for (var i = 0; i < executions.Count; i++)
            {
                var (oldCtx, newCtx, input) = executions[i];
                oldWatch.Start();
                var o = await RunAsync(module, oldCtx, input, ct).ConfigureAwait(false);
                oldWatch.Stop();
                newWatch.Start();
                var n = await RunAsync(module, newCtx, input, ct).ConfigureAwait(false);
                newWatch.Stop();
                if (pass == 0)
                {
                    oldOutcomes[i] = Describe(o, newNames: null);
                    newOutcomes[i] = Describe(n, NewNames(v.Text, newText));
                    Count(o, tally);
                }
            }

            bestOld = Math.Min(bestOld, oldWatch.Elapsed.TotalMilliseconds);
            bestNew = Math.Min(bestNew, newWatch.Elapsed.TotalMilliseconds);
        }

        for (var i = 0; i < executions.Count; i++)
        {
            tally.Values += 1 + oldOutcomes[i].Count(ch => ch == '\n');
            if (!string.Equals(oldOutcomes[i], newOutcomes[i], StringComparison.Ordinal))
            {
                tally.Mismatch($"row {executions[i].Input.SourceRowKey} doc {executions[i].Input.DocumentId} {executions[i].Input.PeriodKey.Value}:\n      old {oldOutcomes[i].Replace("\n", " | ", StringComparison.Ordinal)}\n      new {newOutcomes[i].Replace("\n", " | ", StringComparison.Ordinal)}");
            }
        }

        var literals = Literals(oldScript, v.Text);
        var fed = generated.SelectMany(r => r).Select(a => a.ValueString).Where(s => s is not null).ToHashSet(StringComparer.Ordinal);
        var coverage = new Coverage(
            atoms.Count, tally.AtomsHit.Count, oldScript.Outputs.Count, tally.OutputsWithValue.Count, tally.OutputSubstance.Count,
            tally.RowsWithValues, tally.Rejected, tally.StepError, tally.Missing, tally.Exception, tally.Included, tally.NotMatched, tally.Excluded,
            literals.Count, literals.Count(fed.Contains), generated.SelectMany(r => r).Where(a => a.EntryId is not null).Select(a => a.EntryId).Distinct().Count());
        return new VersionResult(
            v.Code, v.Version, v.VersionId, v.NumericMode.ToString(), tally.Mismatches == 0 ? "equal" : "mismatch", rules,
            months.Count, realRows, caseRows, generated.Count, selectionChecks, tally.Values, tally.Mismatches, bestOld, bestNew, coverage,
            tally.Samples);
    }

    private static async Task<object> RunAsync(ScriptCalculationModule module, CalculationBindingContext context, CalculationInput input, CancellationToken ct)
    {
        try
        {
            return await module.ExecuteAsync(context, input, ct).ConfigureAwait(false);
        }
        catch (DomainException error)
        {
            return error;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or KeyNotFoundException or NullReferenceException
                                          or InvalidCastException or FormatException or OverflowException or IndexOutOfRangeException)
        {
            return error;
        }
    }

    /// <summary>Імена, що є лише в новому тексті (винесені <c>var</c>): їхні кроки трейсу — нові, решта мусить збігтися.</summary>
    private static HashSet<string> NewNames(string oldText, string newText)
    {
        static IEnumerable<string> Names(string text)
            => System.Text.RegularExpressions.Regex.Matches(text, @"\bvar\s+(\w+)").Select(m => m.Groups[1].Value);

        var old = Names(oldText).ToHashSet(StringComparer.Ordinal);
        return Names(newText).Where(n => !old.Contains(n)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Канонічний опис результату рядка: рівність рядків ⇔ побітно той самий результат.</summary>
    internal static string Describe(object outcome, HashSet<string>? newNames)
    {
        var sb = new StringBuilder();
        switch (outcome)
        {
            case CalculationOutput o:
                foreach (var value in o.Values)
                {
                    var bits = decimal.GetBits(value.Value);
                    sb.Append("V ").Append(value.OutputCode).Append('@').Append(value.SubstanceEntryId?.ToString(CultureInfo.InvariantCulture) ?? "-")
                        .Append(' ').Append(value.Kind).Append(' ').Append(value.Value.ToString(CultureInfo.InvariantCulture))
                        .Append(" [").Append(string.Join(',', bits)).Append("] u").Append(value.UnitId).Append(" v").Append(value.MethodologyVersionId).Append('\n');
                }

                sb.Append("M ").Append(o.MissingArguments is null ? "-" : string.Join(',', o.MissingArguments)).Append('\n');
                sb.Append("E ").Append(o.StepError is { } e
                    ? string.Create(CultureInfo.InvariantCulture, $"{e.StepCode}|{e.ErrorCode}|{e.FailedSteps}|{e.AllMissingArgument}")
                    : "-").Append('\n');
                foreach (var step in o.Trace.Where(s => newNames is null || !newNames.Contains(s.StepCode)))
                {
                    sb.Append("T ").Append(step.StepCode).Append('|').Append(step.Value?.ToString(CultureInfo.InvariantCulture) ?? "-")
                        .Append('|').Append(TraceOutcome(step.TraceJson)).Append('|').Append(step.Masked).Append('|').Append(TraceOutcome(step.Detail)).Append('|').Append(step.SubstanceEntryId?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('\n');
                }

                break;
            case DomainException d:
                sb.Append("X ").Append(d.ErrorCode).Append(' ').Append(d.Message);
                if (d.Details is { } details)
                {
                    foreach (var (k, value) in details.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        sb.Append(" |").Append(k).Append('=').Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    }
                }

                break;
            case Exception x:
                sb.Append("X ").Append(x.GetType().Name).Append(' ').Append(x.Message);
                break;
            default:
                sb.Append('?');
                break;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Результат кроку з трейсу: <c>result</c>, <c>unit</c>, <c>masked</c>, <c>error</c>. Текст виразу (<c>expr</c>) і перелік
    /// входів-пояснень (<c>inputs</c>) — опис ТЕКСТУ, а не результату: після вбудовування константи чи винесення виразу вони
    /// змінюються за визначенням, тому не порівнюються.
    /// </summary>
    internal static string TraceOutcome(string? traceJson)
    {
        if (traceJson is null || !traceJson.StartsWith('{'))
        {
            return traceJson ?? "-";
        }

        using var json = JsonDocument.Parse(traceJson);
        var root = json.RootElement;
        string Field(string name) => root.TryGetProperty(name, out var v) ? v.GetRawText() : "~";
        return Field("result") + "/" + Field("unit") + "/" + Field("masked") + "/" + Field("error");
    }

    private static void Count(object outcome, Tally tally)
    {
        switch (outcome)
        {
            case CalculationOutput o:
                if (o.Values.Count > 0)
                {
                    tally.RowsWithValues++;
                }

                foreach (var value in o.Values.Where(x => x.Kind == CalculationResultKind.Output))
                {
                    tally.OutputsWithValue.Add(value.OutputCode);
                    tally.OutputSubstance.Add(value.OutputCode + "@" + value.SubstanceEntryId?.ToString(CultureInfo.InvariantCulture));
                }

                if (o.StepError is not null)
                {
                    tally.StepError++;
                }

                if (o.MissingArguments is { Count: > 0 })
                {
                    tally.Missing++;
                }

                break;
            case DomainException d when IsRowRejection(d):
                tally.Rejected++;
                break;
            default:
                tally.Exception++;
                break;
        }
    }

    private static bool IsRowRejection(DomainException error)
        => error.ErrorCode == "ECR-CALC-0422" && error.Details is { } d && d.TryGetValue("messageKey", out var key)
           && key as string == "err.ECR-CALC-0422.categoryRuleFailed";

    private static (string, string, string, string, string) Selection(RowMatchOutcome m)
        => (string.Join(',', m.Matches.Select(x => x.RowKey + ":" + x.RuleCode)), string.Join(',', m.Excluded ?? []), string.Join(',', m.ExcludedEmpty ?? []),
            string.Join(',', m.ExcludedByKey ?? []), string.Join(',', m.AllRowKeys ?? []) + "|" + m.FilterInert);

    private static void CompareSelection((string, string, string, string, string) a, (string, string, string, string, string) b, string where, Tally tally)
    {
        if (a != b)
        {
            tally.Mismatch($"selection {where}: old {a} new {b}");
        }
    }

    private static CellValueData Cell(CalculationArgument a)
        => new() { ValueNumeric = a.Value, ValueString = a.ValueString, ValueRegistryEntryId = a.EntryId, ValueDate = a.ValueDate };

    /// <summary>Атоми <c>where</c>/<c>active when</c> (кожна пара колонка-значення) — для покриття.</summary>
    private static IEnumerable<MatchNode> MatchAtoms(CompiledScript script)
    {
        static IEnumerable<MatchNode> Of(MatchNode? node)
            => node switch
            {
                MatchAnd a => Of(a.Left).Concat(Of(a.Right)),
                MatchOr o => Of(o.Left).Concat(Of(o.Right)),
                MatchNot n => Of(n.Operand),
                MatchEquals e => [e with { Negated = false }],
                MatchIn i => i.Values.Select(value => (MatchNode)new MatchEquals(i.Column, value, false)),
                _ => [],
            };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var clause in script.Rows)
        {
            foreach (var atom in Of(clause.Where).Concat(Of(clause.Active)))
            {
                var e = (MatchEquals)atom;
                if (seen.Add(e.Column + "=" + e.Value))
                {
                    yield return atom;
                }
            }
        }
    }

    /// <summary>Рядкові літерали тексту — для покриття «літерал подано на вхід».</summary>
    private static List<string> Literals(CompiledScript script, string text)
    {
        _ = script;
        return [.. ScriptOptimizer.StringLiterals(text)];
    }

    // ───── генерація рядків ─────

    /// <summary>Пул значень аргументу.</summary>
    internal sealed record ArgumentPool(string Code, IReadOnlyList<CalculationArgument> Values);

    /// <summary>
    /// Генерує рядки (зерно фіксоване): перші — «по колу» (кожне значення кожного пулу хоч раз: усі літерали, записи довідників,
    /// межові числа); далі навпіл — (1) реальний/еталонний рядок з 1–3 заміненими аргументами (живі гілки значень) і
    /// (2) цілком випадковий рядок із пулів, де 8 % аргументів відсутні.
    /// </summary>
    /// <param name="pools">Пули значень аргументів.</param>
    /// <param name="seeds">Реальні й еталонні рядки.</param>
    /// <param name="count">Мінімум рядків.</param>
    /// <param name="seed">Зерно.</param>
    internal static List<List<CalculationArgument>> Generate(
        IReadOnlyList<ArgumentPool> pools, IReadOnlyList<IReadOnlyList<CalculationArgument>> seeds, int count, int seed)
    {
        var random = new Random(seed);
        var live = pools.Where(p => p.Values.Count > 0).ToList();
        var rows = new List<List<CalculationArgument>>();
        var roundRobin = live.Count == 0 ? 0 : live.Max(p => p.Values.Count);
        var total = Math.Max(count, roundRobin);
        for (var i = 0; i < total; i++)
        {
            if (i < roundRobin)
            {
                // По колу зі зсувом за пулом: різні комбінації, кожне значення — хоч раз.
                rows.Add([.. live.Select((pool, k) => pool.Values[(i + (k * 7)) % pool.Values.Count])]);
                continue;
            }

            if (seeds.Count > 0 && random.Next(2) == 0)
            {
                var row = seeds[random.Next(seeds.Count)].ToList();
                for (var change = random.Next(1, 4); change > 0 && live.Count > 0; change--)
                {
                    var pool = live[random.Next(live.Count)];
                    row.RemoveAll(a => string.Equals(a.ArgumentCode, pool.Code, StringComparison.OrdinalIgnoreCase));
                    if (random.Next(100) >= 8)
                    {
                        row.Add(pool.Values[random.Next(pool.Values.Count)]);
                    }
                }

                rows.Add(row);
                continue;
            }

            var fresh = new List<CalculationArgument>();
            foreach (var pool in live)
            {
                if (random.Next(100) >= 8)
                {
                    fresh.Add(pool.Values[random.Next(pool.Values.Count)]);
                }
            }

            rows.Add(fresh);
        }

        return rows;
    }

    /// <summary>Метадані копії (лише читання): екземпляри таблиць, колонки, записи довідників.</summary>
    internal sealed class Metadata(string connection)
    {
        /// <summary>Екземпляр таблиці.</summary>
        internal sealed record Instance(long Id, long DocumentId, int PeriodKey, string TableCode);

        /// <summary>Екземпляри таблиць з кодами.</summary>
        public async Task<IReadOnlyList<Instance>> InstancesAsync(IReadOnlyList<string> tableCodes, CancellationToken ct)
        {
            var list = new List<Instance>();
            if (tableCodes.Count == 0)
            {
                return list;
            }

            await using var c = new SqlConnection(connection);
            await c.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT ti.Id, ti.DocumentId, ti.PeriodKey, td.Code FROM doc.TableInstance ti JOIN cfg.TableDef td ON td.Id = ti.TableDefId "
                              + "WHERE td.Code IN (SELECT value FROM STRING_SPLIT(@codes, ',')) ORDER BY ti.DocumentId, ti.PeriodKey, ti.Id";
            cmd.Parameters.AddWithValue("@codes", string.Join(',', tableCodes));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(new Instance(Long(r, 0), Long(r, 1), (int)Long(r, 2), r.GetString(3)));
            }

            return list;
        }

        /// <summary>
        /// Пули аргументів для полів, які читає скрипт (і колонок умов): значення з даних і еталонів, усі записи довідника колонки
        /// Lookup, усі рядкові літерали тексту, порожньо/пусто, межові числа й похідні від даних.
        /// </summary>
        public async Task<IReadOnlyList<ArgumentPool>> PoolsAsync(
            CompiledScript script, string scriptText, IReadOnlyList<string> tableCodes, IReadOnlyList<CalculationArgument> observed, CancellationToken ct)
        {
            var fields = script.RowFields.Select(f => f.Name).Concat(script.MatchColumns).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var columns = new Dictionary<string, (CellDataType Type, int? Registry, int? Unit)>(StringComparer.OrdinalIgnoreCase);
            var registryEntries = new Dictionary<int, List<long>>();
            var entryRegistry = new Dictionary<long, int>();
            await using (var c = new SqlConnection(connection))
            {
                await c.OpenAsync(ct).ConfigureAwait(false);
                await using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT c.Code, c.DataType, c.LookupRegistryDefId, c.UnitId FROM cfg.ColumnDef c JOIN cfg.TableDef td ON td.Id = c.TableDefId
                        WHERE td.Code IN (SELECT value FROM STRING_SPLIT(@codes, ',')) AND c.IsDeleted = 0
                        UNION ALL
                        SELECT a.Alias, c.DataType, c.LookupRegistryDefId, c.UnitId FROM cfg.MonthInputAlias a JOIN cfg.ColumnDef c ON c.Id = a.ColumnDefId
                        JOIN cfg.TableDef td ON td.Id = a.TableDefId WHERE td.Code IN (SELECT value FROM STRING_SPLIT(@codes, ','))
                        """;
                    cmd.Parameters.AddWithValue("@codes", string.Join(',', tableCodes));
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                    {
                        columns.TryAdd(r.GetString(0), ((CellDataType)Long(r, 1), r.IsDBNull(2) ? null : (int)Long(r, 2), r.IsDBNull(3) ? null : (int)Long(r, 3)));
                    }
                }

                var observedEntries = observed.Where(a => a.EntryId is not null).Select(a => a.EntryId!.Value).Distinct().ToList();
                var registryIds = columns.Values.Where(x => x.Registry is not null).Select(x => x.Registry!.Value).Distinct().ToList();
                await using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT e.Id, e.RegistryDefId FROM dic.RegistryEntry e
                        WHERE e.IsDeleted = 0 AND (e.RegistryDefId IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@regs, ','))
                           OR e.RegistryDefId IN (SELECT x.RegistryDefId FROM dic.RegistryEntry x WHERE x.Id IN (SELECT CAST(value AS bigint) FROM STRING_SPLIT(@ids, ','))))
                        """;
                    cmd.Parameters.AddWithValue("@regs", string.Join(',', registryIds));
                    cmd.Parameters.AddWithValue("@ids", string.Join(',', observedEntries));
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var id = Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture);
                        var reg = Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture);
                        entryRegistry[id] = reg;
                        (registryEntries.TryGetValue(reg, out var list) ? list : registryEntries[reg] = []).Add(id);
                    }
                }
            }

            var literals = new HashSet<string>(StringComparer.Ordinal);
            foreach (var clause in script.Rows)
            {
                foreach (var t in Texts(clause.Where).Concat(Texts(clause.Active)))
                {
                    literals.Add(t);
                }
            }

            foreach (var s in ScriptOptimizer.StringLiterals(scriptText))
            {
                literals.Add(s);
            }

            var thresholds = ScriptOptimizer.NumberLiterals(scriptText)
                .Where(t => Math.Abs(t) <= 1_000_000_000_000m)
                .Order()
                .Take(120)
                .ToList();
            var pools = new List<ArgumentPool>();
            foreach (var field in fields)
            {
                var seen = observed.Where(a => string.Equals(a.ArgumentCode, field, StringComparison.OrdinalIgnoreCase)).ToList();
                var values = new List<CalculationArgument>();
                var keys = new HashSet<string>(StringComparer.Ordinal);
                void Add(CalculationArgument a)
                {
                    var k = string.Create(CultureInfo.InvariantCulture, $"{a.Value}|{a.ValueString}|{a.EntryId}|{a.UnitId}|{a.ValueDate:O}");
                    if (keys.Add(k))
                    {
                        values.Add(a);
                    }
                }

                columns.TryGetValue(field, out var column);
                var unit = column.Unit ?? seen.FirstOrDefault(a => a.UnitId is not null)?.UnitId;
                foreach (var a in seen)
                {
                    Add(a with { ArgumentCode = field });
                }

                // Порожня комірка (значення немає) — окремо від «аргументу немає» (його дає генератор пропуском).
                Add(new CalculationArgument(field, null, null, unit));
                var isLookup = column.Type == CellDataType.Lookup || seen.Any(a => a.EntryId is not null);
                var isText = column.Type == CellDataType.String || (column.Registry is null && column.Type != CellDataType.Lookup && seen.Any(a => a.ValueString is not null));
                var isNumber = column.Type is CellDataType.Decimal or CellDataType.Int or CellDataType.Calculated or CellDataType.Formula
                               || seen.Any(a => a.Value is not null) || (!isLookup && !isText);
                if (isLookup)
                {
                    var registries = new HashSet<int>();
                    if (column.Registry is { } reg)
                    {
                        registries.Add(reg);
                    }

                    foreach (var a in seen.Where(a => a.EntryId is not null && entryRegistry.ContainsKey(a.EntryId.Value)))
                    {
                        registries.Add(entryRegistry[a.EntryId!.Value]);
                    }

                    foreach (var id in registries.SelectMany(r => registryEntries.GetValueOrDefault(r) ?? []))
                    {
                        Add(new CalculationArgument(field, null, null, unit, id));
                    }
                }

                if (isText)
                {
                    Add(new CalculationArgument(field, null, string.Empty, unit));
                    Add(new CalculationArgument(field, null, "  ", unit));
                    Add(new CalculationArgument(field, null, "zz-fuzz-unknown", unit));
                    foreach (var literal in literals)
                    {
                        Add(new CalculationArgument(field, null, literal, unit));
                    }
                }

                if (isNumber)
                {
                    foreach (var b in Boundary)
                    {
                        Add(new CalculationArgument(field, b, null, unit));
                    }

                    // Пороги й множники зі скрипту: саме число і ±1, ±0.1, ±0.01 одиниці його останнього розряду (73.6 → 73.5/73.7,
                    // 73.59/73.61, 73.599/73.601): зсув порога чи числа на розряд дає інший результат на цих входах.
                    foreach (var t in thresholds)
                    {
                        Add(new CalculationArgument(field, t, null, unit));
                        var step = Ulp(t);
                        for (var k = 0; k < 3; k++, step /= 10m)
                        {
                            Add(new CalculationArgument(field, t - step, null, unit));
                            Add(new CalculationArgument(field, t + step, null, unit));
                        }
                    }

                    foreach (var a in seen.Where(a => a.Value is { } x && x != 0m).Take(20))
                    {
                        Add(new CalculationArgument(field, -a.Value, null, a.UnitId ?? unit));
                        Add(new CalculationArgument(field, a.Value * 1000m, null, a.UnitId ?? unit));
                        Add(new CalculationArgument(field, decimal.Round(a.Value!.Value / 1000m, 20), null, a.UnitId ?? unit));
                    }
                }

                pools.Add(new ArgumentPool(field, values));
            }

            return pools;
        }

        /// <summary>Одиниця останнього розряду числа за його масштабом (73.6 → 0.1, 7360 → 1).</summary>
        private static decimal Ulp(decimal value)
        {
            var scale = (decimal.GetBits(value)[3] >> 16) & 0xFF;
            var step = 1m;
            for (var i = 0; i < scale; i++)
            {
                step /= 10m;
            }

            return step;
        }

        private static long Long(SqlDataReader r, int i) => Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

        private static IEnumerable<string> Texts(MatchNode? node)
            => node switch
            {
                MatchAnd a => Texts(a.Left).Concat(Texts(a.Right)),
                MatchOr o => Texts(o.Left).Concat(Texts(o.Right)),
                MatchNot n => Texts(n.Operand),
                MatchEquals { Value: MatchValue.Text t } => [t.Value],
                MatchIn i => i.Values.OfType<MatchValue.Text>().Select(t => t.Value),
                _ => [],
            };
    }
}
