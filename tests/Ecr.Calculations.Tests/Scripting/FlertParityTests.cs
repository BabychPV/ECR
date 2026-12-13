// tests/Ecr.Calculations.Tests/Scripting/FlertParityTests.cs
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.MethodologyScriptMigration.Flaring;
using Ecr.Scripting;
using Ecr.TestKit;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ integ-flert-methodologies (DESIGN-pi-composition-methodology v2, AC-1, AC-2): паритет розрахунків факелів FLERT зі старою
/// системою: рядки — результат САМОГО запиту суб'єкта, далі той самий шлях, що в прогоні суб'єкта (<see cref="RunCalcSubjectHandler.RowsOf"/>,
/// версія на дату рядка, модуль скриптів з межами місяця й проєктом джерела <c>DOCVALUE</c>), очікування — <c>CalcResult_*</c>.
/// </summary>
/// <remarks>
/// Рішення людини 10.12: реальні формули, константи й рядки факелів — дані замовника, у публічному репозиторії їх немає.
/// <list type="bullet">
/// <item>CI: вигаданий каталог <c>tools/flert/example</c> + <see cref="FlertSyntheticFixture"/> (вигадані факели, потоки, склади,
/// випадкові об'єми), очікування рахує тест сам за вигаданими формулами — перевіряє переклад генератора й шлях прогону.</item>
/// <item>Локально: реальний каталог (<c>ECR_FLERT_LEGACY_DIR</c>, типово <c>C:\EcrData\flert-legacy</c>) на реальних витягах
/// <c>flert-parity-*.json.gz</c> (<c>ECR_FLERT_PARITY_DIR</c>, типово <c>C:\EcrData\flert-parity</c>;
/// <c>tools/flert/Compare-FlertParity.ps1</c>).</item>
/// </list>
/// </remarks>
public sealed class FlertParityTests(ITestOutputHelper log)
{
    /// <summary>Допуск AC-1: відносна різниця; значення, менші за <see cref="Tiny"/>, порівнюються абсолютно.</summary>
    private const decimal MaxRelative = 0.000001m;

    private const decimal Tiny = 0.000000001m;

    /// <summary>Змінна середовища: тека з витягами старої системи (ПОЗА git: реальні рядки факелів у репозиторій не йдуть).</summary>
    public const string ParityDirectoryVariable = "ECR_FLERT_PARITY_DIR";

    /// <summary>Тека витягів за замовчуванням.</summary>
    public const string DefaultParityDirectory = @"C:\EcrData\flert-parity";

    /// <summary>Префікс синтетичного витягу в даних теорії: <c>synthetic:&lt;місяць&gt;</c>.</summary>
    public const string SyntheticPrefix = "synthetic:";

    /// <summary>
    /// Виходи старої системи, які свідомо не перенесено: <c>An_*</c> — текстові діагностики (CalculationResult.Value лише число).
    /// Будь-який інший розбіг набору виходів рядка — червоний.
    /// </summary>
    public static bool IsNotPorted(string legacyColumn) => legacyColumn.StartsWith("An_", StringComparison.Ordinal);

    /// <summary>
    /// Синтетичні витяги вигаданого каталогу (завжди, також у CI) і кожен реальний витяг <c>flert-parity-*.json.gz</c> із локальної
    /// теки (<see cref="ParityDirectoryVariable"/>, типово <see cref="DefaultParityDirectory"/>) — проти реального каталогу. Немає теки —
    /// лише синтетичні: тест не пропускається, а перевіряє те, що є.
    /// </summary>
    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (var month in FlertSyntheticFixture.Months)
        {
            data.Add(SyntheticPrefix + month);
        }

        var local = LocalDirectory();
        if (Directory.Exists(local))
        {
            foreach (var file in Directory.GetFiles(local, "flert-parity-*.json.gz").Order(StringComparer.Ordinal))
            {
                data.Add(file);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    [Trait("Acceptance", "AC-2")]
    public async Task Паритет_зі_старою_системою(string fixture)
    {
        var synthetic = fixture.StartsWith(SyntheticPrefix, StringComparison.Ordinal);
        var catalog = synthetic ? FlertCatalogs.Example : FlertCatalogs.Local;
        var data = synthetic ? FlertSyntheticFixture.Build(catalog, fixture[SyntheticPrefix.Length..]) : Load(fixture);
        var problems = new List<string>();
        IReadOnlyList<ParityDeviation> deviations = synthetic ? [] : LoadDeviations(catalog.Directory);
        foreach (var subject in catalog.Subjects)
        {
            var part = data.Subjects.Single(s => s.Code == subject.Code);
            var (deviated, deviatedRows) = ApplyDeviations(deviations, subject.Code, part.Expected);
            if (deviatedRows > 0)
            {
                part = part with { Expected = deviated };
                log.WriteLine($"{data.Month} {subject.Code}: {deviatedRows} legacy rows read through documented deviations "
                              + string.Join(", ", deviations.Where(d => d.Subjects.Contains(subject.Code)).Select(d => d.Decision)));
            }
            if (part.Rows.Count == 0 && part.Expected.Count == 0 && subject.Code.StartsWith("FLERT_TOX_", StringComparison.Ordinal))
            {
                // ✎ integ-flert-tox: лише TOX — місяць, де ні запит, ні стара система нічого не мають (напр. 2025-03: TOX у legacy — з 2026-01).
                // Витяг TOX бере ВСІ результати старої системи за місяць, а не лише ключі запиту: запит, що загубив рядки, тут не
                // сховається. Решта суб'єктів (INT/CONT) без рядків лишаються червоними, як і до цієї lane.
                log.WriteLine($"{data.Month} {subject.Code}: no source rows and no legacy results in the month");
                continue;
            }

            var report = await EvaluateAsync(catalog, subject, part, data);
            log.WriteLine(
                $"{(synthetic ? "synthetic" : "legacy")} {data.Month} {subject.Code}: source rows {part.Rows.Count}, legacy results {part.Expected.Count}, ECR results {report.WithResult.Count}, "
                + $"compared values {report.Compared}, max rel {report.MaxRelative:E2}, rows differing {report.Differing.Count}");
            foreach (var line in report.Differing.Take(20))
            {
                log.WriteLine("    " + line);
            }

            if (report.Compared == 0)
            {
                problems.Add($"{subject.Code}: nothing compared");
            }

            var onlyLegacy = part.Expected.Keys.Except(report.WithResult).Order(StringComparer.Ordinal).ToList();
            var onlyEcr = report.WithResult.Except(part.Expected.Keys).Order(StringComparer.Ordinal).ToList();
            if (onlyLegacy.Count > 0 || onlyEcr.Count > 0)
            {
                problems.Add($"{subject.Code}: rows with a result differ (only legacy: {string.Join(", ", onlyLegacy.Take(5))}; "
                             + $"only ECR: {string.Join(", ", onlyEcr.Take(5))}; {report.Reasons})");
            }

            if (report.Differing.Count > 0)
            {
                problems.Add($"{subject.Code}: {report.Differing.Count} rows differ, first: {report.Differing[0]}");
            }

            if (report.CodeMismatches.Count > 0)
            {
                problems.Add($"{subject.Code}: output codes differ from legacy columns in {report.CodeMismatches.Count} rows, first: {report.CodeMismatches[0]}");
            }

            // Версія місяця має бути в маніфесті паритету: саме за ним flert-provision ставить testsPassed.
            var month = DateOnly.ParseExact(data.Month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (catalog.VersionOn(subject.Code, month) is { } used)
            {
                var evidence = catalog.EvidenceFor(used, HashOf(used));
                if (evidence is null)
                {
                    problems.Add($"{subject.Code}: version {used.Name} (in effect in {data.Month}) is not in {catalog.Directory}/parity-verified.json");
                }
                else if (evidence.Months is { Count: > 0 } months && (!months.Contains(data.Month) || evidence.Rows is not > 0))
                {
                    // ✎ fx-calc-subject-followups AC-9: доказ у маніфесті — місяці й кількість рядків; місяць цього прогону серед них.
                    problems.Add($"{subject.Code}: manifest entry {used.Name} lists months {string.Join(", ", months)} / rows {evidence.Rows}, not {data.Month}");
                }
            }
        }

        Assert.True(problems.Count == 0, $"{data.Month}:{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Відхилення_від_legacy_переписує_ключ_і_значення_лише_своїх_рядків()
    {
        ParityDeviation[] deviations =
        [
            new("D-601", ["FLERT_TOX_SG"], ";Train 1;(Normal|Bypass);481B;$", ";Train 1;$1;481A;",
                new Dictionary<string, IReadOnlyDictionary<string, decimal>> { ["FCID_SG"] = new Dictionary<string, decimal> { ["2046"] = 2048 } }),
        ];
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal)
        {
            ["E;2026-03-01;SOR;Train 1;Normal;481B;"] = new Dictionary<string, decimal> { ["FCID_SG"] = 2046.0000m, ["H2S"] = 5 },
            ["E;2026-03-01;SOR;Train 2;Normal;481B;"] = new Dictionary<string, decimal> { ["FCID_SG"] = 2046m, ["H2S"] = 5 },
        };

        var (sg, rows) = ApplyDeviations(deviations, "FLERT_TOX_SG", expected);
        var (other, none) = ApplyDeviations(deviations, "FLERT_TOX_AGR", expected);

        Assert.Equal(1, rows);
        Assert.Equal(2048m, sg["E;2026-03-01;SOR;Train 1;Normal;481A;"]["FCID_SG"]);
        Assert.Equal(5m, sg["E;2026-03-01;SOR;Train 1;Normal;481A;"]["H2S"]);
        Assert.Equal(2046m, sg["E;2026-03-01;SOR;Train 2;Normal;481B;"]["FCID_SG"]);
        Assert.Equal(0, none);
        Assert.Same(expected, other);
    }

    /// <summary>
    /// Свідоме відхилення від старої системи (рішення <c>D-nnn</c> у <c>docs/tz/10-decisions.md</c>): ключ рядка legacy, що відповідає
    /// <see cref="KeyPattern"/>, переписується на <see cref="KeyReplace"/>, а значення колонок — за мапою «legacy → ECR». Решта колонок і
    /// рядків порівнюється як і раніше. Файл <c>parity-deviations.json</c> лежить у теці каталогу (реальний — поза git, як і витяги).
    /// </summary>
    internal sealed record ParityDeviation(
        string Decision,
        IReadOnlyList<string> Subjects,
        string KeyPattern,
        string KeyReplace,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> Values);

    private static readonly JsonSerializerOptions DeviationJson = new() { PropertyNameCaseInsensitive = true };

    internal static IReadOnlyList<ParityDeviation> LoadDeviations(string directory)
    {
        var path = Path.Combine(directory, "parity-deviations.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<ParityDeviation>>(File.ReadAllText(path), DeviationJson) ?? []
            : [];
    }

    internal static (IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> Expected, int Rows) ApplyDeviations(
        IReadOnlyList<ParityDeviation> deviations, string subject, IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> expected)
    {
        var own = deviations.Where(d => d.Subjects.Contains(subject)).ToList();
        if (own.Count == 0)
        {
            return (expected, 0);
        }

        var result = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        var rows = 0;
        foreach (var (key, values) in expected)
        {
            var newKey = key;
            var newValues = values;
            foreach (var deviation in own.Where(d => Regex.IsMatch(key, d.KeyPattern, RegexOptions.CultureInvariant)))
            {
                rows++;
                newKey = Regex.Replace(newKey, deviation.KeyPattern, deviation.KeyReplace, RegexOptions.CultureInvariant);
                var copy = newValues.ToDictionary(StringComparer.Ordinal);
                foreach (var (column, map) in deviation.Values)
                {
                    if (copy.TryGetValue(column, out var legacy)
                        && map.FirstOrDefault(m => decimal.Parse(m.Key, CultureInfo.InvariantCulture) == legacy) is { Key: not null } hit)
                    {
                        copy[column] = hit.Value;
                    }
                }

                newValues = copy;
            }

            result[newKey] = newValues;
        }

        return (result, rows);
    }

    // ─── Прогін суб'єкта на витягу ────────────────────────────────────────────

    internal sealed record SubjectReport(
        HashSet<string> WithResult, int Compared, decimal MaxRelative, List<string> Differing, string Reasons, List<string> CodeMismatches);

    internal static async Task<SubjectReport> EvaluateAsync(FlertCatalog catalog, FlertSubject subject, FixtureSubject part, FixtureData data)
    {
        var (outputs, rejected) = await RunAsync(catalog, subject, part, data);
        var withResult = new HashSet<string>(StringComparer.Ordinal);
        var differing = new List<string>();
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var codeMismatches = new List<string>();
        var compared = 0;
        var maxRelative = 0m;
        foreach (var output in outputs)
        {
            var key = output.SourceRowKey!;
            if (output.Values.Count == 0)
            {
                var reason = (output.Trace.Count > 0 ? output.Trace[^1].StepCode : null) ?? output.StepError?.ErrorCode ?? "no values";
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                continue;
            }

            withResult.Add(key);
            if (!part.Expected.TryGetValue(key, out var expected))
            {
                continue;
            }

            // Набір виходів рядка = колонки CalcResult_* старої системи (крім свідомо не перенесених): зайвий чи бракуючий — червоне.
            var ecrCodes = output.Values.Select(v => v.OutputCode).ToHashSet(StringComparer.Ordinal);
            var missing = expected.Keys.Where(c => !ecrCodes.Contains(c) && !IsNotPorted(c)).Order(StringComparer.Ordinal).ToList();
            var extra = ecrCodes.Where(c => !expected.ContainsKey(c)).Order(StringComparer.Ordinal).ToList();
            if (missing.Count > 0 || extra.Count > 0)
            {
                codeMismatches.Add($"{key}: missing [{string.Join(", ", missing)}], extra [{string.Join(", ", extra)}]");
            }

            var bad = new List<string>();
            foreach (var value in output.Values)
            {
                if (!expected.TryGetValue(value.OutputCode, out var legacy))
                {
                    continue;
                }

                compared++;
                var difference = Math.Abs(value.Value - legacy);
                var relative = Math.Abs(legacy) > Tiny ? difference / Math.Abs(legacy) : difference;
                maxRelative = Math.Max(maxRelative, relative);
                if (relative > MaxRelative)
                {
                    bad.Add(string.Create(CultureInfo.InvariantCulture, $"{value.OutputCode} legacy={legacy} ecr={value.Value}"));
                }
            }

            if (bad.Count > 0)
            {
                differing.Add($"{key}: {string.Join("; ", bad.Take(4))}");
            }
        }

        return new SubjectReport(
            withResult, compared, maxRelative, differing, $"rejected {rejected}; " + string.Join(", ", reasons.Select(r => $"{r.Key} x{r.Value}")),
            codeMismatches);
    }

    internal static async Task<(List<CalculationOutput> Outputs, int Rejected)> RunAsync(
        FlertCatalog catalog, FlertSubject subject, FixtureSubject part, FixtureData data)
    {
        var periodKey = int.Parse(data.Month.Replace("-", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture);
        var bounds = RunCalcSubjectHandler.Bounds(periodKey);
        var info = new CalcSubjectInfo(
            1, subject.Code, subject.Name, 1, "FLERT", ExternalTransport.Sql, subject.Query,
            [.. subject.Key.Split(';')], subject.Date, 1, subject.Code, subject.Grain, subject.UsesHse400 ? 1 : null, true);
        var rows = RunCalcSubjectHandler.RowsOf(info, part.Table(), periodKey);

        var registries = data.Registry();
        var outputs = new List<CalculationOutput>(rows.Count);
        var rejected = 0;
        foreach (var group in rows.GroupBy(r => catalog.VersionOn(subject.Code, r.Date ?? bounds.PeriodEnd)))
        {
            Assert.NotNull(group.Key);
            var stand = new ScriptStand(group.Key!.Text, NumericMode.Legacy)
            {
                RegistryLoader = new SnapshotLoader(registries),
                Bounds = (bounds.PeriodStart, bounds.PeriodEnd),
                SourceDocuments = new Hse400Values(data),
            };
            stand.RegistryDefinitions.AddRange(registries.Registries);

            // Той самий шлях, що прогін суб'єкта: CalcSubjectEvaluator → версія на дату рядка → модуль скриптів.
            var version = new MethodologyVersion(
                ScriptStand.MethodologyId, group.Key.EffectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                CalculationLevel.Configuration, 1, DateTime.UnixEpoch, MethodologyEngine.Script);
            version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.Off);
            version.SetScript(group.Key.Text, Ecr.Scripting.ScriptCompiler.Hash(group.Key.Text));
            version.Publish(1, "parity", group.Key.EffectiveFrom, testsPassed: true, DateTime.UnixEpoch);
            typeof(Entity<int>).GetProperty("Id")!.SetValue(version, ScriptStand.VersionId);
            stand.Store.GetPublishedVersionsAsync(ScriptStand.MethodologyId, Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<MethodologyVersion>)[version]);

            var evaluation = await new CalcSubjectEvaluator(stand.Store, stand.Module).EvaluateAsync(
                new CalcSubjectEvaluationRequest(ScriptStand.MethodologyId, periodKey, bounds, info.SourceProjectId, [.. group]),
                CancellationToken.None);
            Assert.Equal(0, evaluation.RowsWithoutVersion);
            rejected += evaluation.RowsRejected;
            outputs.AddRange(evaluation.Outputs);
        }

        return (outputs, rejected);
    }

    // ─── Витяг ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Маніфест паритету каталогу (<c>parity-verified.json</c>) = його скрипти: змінений після звірки текст червоний, доки паритет
    /// не перезапущено й хеш не оновлено (flert-provision інакше не опублікує версію). Вигаданий каталог — завжди, реальний — де є.
    /// </summary>
    [Theory]
    [MemberData(nameof(FlertCatalogs.Names), MemberType = typeof(FlertCatalogs))]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-3")]
    public void Маніфест_паритету_збігається_зі_скриптами_каталогу(string catalogName)
    {
        var catalog = FlertCatalogs.ByName(catalogName);
        Assert.NotEmpty(catalog.ParityVerified);
        var stale = new List<string>();
        foreach (var entry in catalog.ParityVerified)
        {
            var script = catalog.Versions.SingleOrDefault(v => v.Name == entry.Script);
            if (script is null || !string.Equals(HashOf(script), entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                stale.Add($"{entry.Script}: manifest {entry.Sha256}, script {(script is null ? "missing" : HashOf(script))}");
            }
        }

        Assert.True(stale.Count == 0, $"{catalog.Directory}/parity-verified.json is stale:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
        Assert.All(catalog.Subjects, s => Assert.Contains(catalog.ParityVerified, e => e.Script.StartsWith(s.Code + "@", StringComparison.Ordinal)));
    }

    internal static string HashOf(FlertScriptVersion script) => Convert.ToHexStringLower(ScriptCompiler.Hash(script.Text));

    internal static string LocalDirectory()
        => Environment.GetEnvironmentVariable(ParityDirectoryVariable) is { Length: > 0 } dir ? dir : DefaultParityDirectory;

    internal static FixtureData Load(string file)
    {
        using var stream = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
        using var json = JsonDocument.Parse(stream);
        var root = json.RootElement;
        var subjects = root.GetProperty("subjects").EnumerateArray().Select(s => new FixtureSubject(
            s.GetProperty("code").GetString()!,
            [.. s.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!)],
            [.. s.GetProperty("types").EnumerateArray().Select(c => c.GetString()!)],
            [.. s.GetProperty("rows").EnumerateArray().Select(r => (IReadOnlyList<string?>)[.. r.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? null : v.GetString())])],
            s.GetProperty("expected").EnumerateObject().ToDictionary(
                e => e.Name,
                e => (IReadOnlyDictionary<string, decimal>)e.Value.EnumerateObject().ToDictionary(
                    v => v.Name, v => decimal.Parse(v.Value.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture), StringComparer.Ordinal),
                StringComparer.Ordinal))).ToList();

        var hse400 = new List<SourceDocumentValue>();
        var month = int.Parse(root.GetProperty("month").GetString()![5..7], CultureInfo.InvariantCulture);
        if (root.GetProperty("hse400").ValueKind == JsonValueKind.Object)
        {
            foreach (var table in root.GetProperty("hse400").EnumerateObject())
            {
                foreach (var row in table.Value.EnumerateObject())
                {
                    hse400.Add(new SourceDocumentValue(
                        month, table.Name, row.Name, decimal.Parse(row.Value.GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture)));
                }
            }
        }

        var entries = root.GetProperty("registry").EnumerateArray().Select(e => new FixtureEntry(
            e.GetProperty("id").GetInt64(),
            e.GetProperty("reg").GetString()!,
            e.GetProperty("code").GetString()!,
            e.GetProperty("from").GetString() is { } from ? DateOnly.Parse(from, CultureInfo.InvariantCulture) : null,
            e.GetProperty("to").GetString() is { } to ? DateOnly.Parse(to, CultureInfo.InvariantCulture) : null,
            e.GetProperty("values").EnumerateObject().ToDictionary(v => v.Name, v => Value(v.Value), StringComparer.Ordinal))).ToList();

        return new FixtureData(root.GetProperty("month").GetString()!, subjects, hse400.Count == 0 ? null : hse400, entries);
    }

    private static object? Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.GetInt64(),
        _ => value.GetString(),
    };

    internal sealed record FixtureSubject(
        string Code,
        IReadOnlyList<string> Columns,
        IReadOnlyList<string> Types,
        IReadOnlyList<IReadOnlyList<string?>> Rows,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> Expected)
    {
        public ExternalTable Table()
            => new(Columns, [.. Rows.Select(r => (IReadOnlyList<object?>)[.. r.Select((v, i) => Typed(v, Types[i]))])], false);

        private static object? Typed(string? value, string type) => value is null
            ? null
            : type switch
            {
                "n" => decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture),
                "d" => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.None),
                _ => value,
            };
    }

    internal sealed record FixtureEntry(long Id, string Registry, string Code, DateOnly? From, DateOnly? To, IReadOnlyDictionary<string, object?> Values);

    internal sealed record FixtureData(string Month, IReadOnlyList<FixtureSubject> Subjects, IReadOnlyList<SourceDocumentValue>? Hse400, IReadOnlyList<FixtureEntry> Entries)
    {
        public RegistrySnapshotSource Registry() => new FixtureRegistries(Entries).Build();
    }

    /// <summary>HSE400 проєкту 1 за рік витягу: склад старої системи за місяць витягу; іншого року немає (як у старій системі).</summary>
    internal sealed class Hse400Values(FixtureData data) : ISourceDocumentValues
    {
        public Task<int?> ProjectOfDocumentAsync(long documentId, CancellationToken ct) => Task.FromResult<int?>(1);

        public Task<SourceDocumentData?> GetAsync(int projectId, string templateCode, int year, CancellationToken ct)
            => Task.FromResult(
                data.Hse400 is { } values && projectId == 1 && templateCode == "HSE400"
                && year == int.Parse(data.Month[..4], CultureInfo.InvariantCulture)
                    ? new SourceDocumentData(values)
                    : null);

        public Task<IReadOnlyList<SourceTemplateShape>> ListSourceTemplatesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceTemplateShape>>([]);
    }

    /// <summary>Довідники складу ECR з витягу: ті самі описи полів і ключі, що в базі (cfg.RegistryDef 79–82).</summary>
    private sealed class FixtureRegistries(IReadOnlyList<FixtureEntry> entries)
    {
        private static readonly (string Code, int Id, bool Temporal, (string Field, CellDataType Type, string? Target)[] Fields)[] Shapes =
        [
            ("COMPONENT", 1, false, []),
            ("STREAM", 2, false, [("LEGACY_ID", CellDataType.Int, null), ("IS_ONSHORE", CellDataType.Bool, null)]),
            ("STREAM_CASE", 3, true, [("STREAM", CellDataType.Lookup, "STREAM"), ("CASE_NAME", CellDataType.String, null),
                ("T_C", CellDataType.Decimal, null), ("NO_COMPOSITION", CellDataType.Bool, null), ("LEGACY_COMPOSITION_ID", CellDataType.Int, null)]),
            ("GAS_COMPOSITION", 4, false, [("CASE", CellDataType.Lookup, "STREAM_CASE"), ("COMPONENT", CellDataType.Lookup, "COMPONENT"),
                ("MOL_PCT", CellDataType.Decimal, null)]),
        ];

        public RegistrySnapshotSource Build()
        {
            var defs = new List<RegistryDef>();
            var keys = new List<RegistryKeyDef>();
            var fields = new Dictionary<(string Registry, string Field), (int Id, CellDataType Type)>();
            foreach (var (code, id, temporal, shape) in Shapes)
            {
                var def = new RegistryDef(EcrCode.Create(code), Text(code), temporal);
                SetId(def, id);
                var ordinal = 0;
                foreach (var (field, type, target) in shape)
                {
                    var fieldId = (id * 100) + (++ordinal);
                    var item = new RegistryFieldDef(id, EcrCode.Create(field), Text(field), type, ordinal);
                    SetId(item, fieldId);
                    if (target is not null)
                    {
                        item.PointTo(Shapes.Single(s => s.Code == target).Id);
                        if (code == "GAS_COMPOSITION" && field == "CASE")
                        {
                            item.ComposeInto(ParentDeletePolicy.Cascade);
                        }
                    }

                    def.AddField(item);
                    fields[(code, field)] = (fieldId, type);
                }

                defs.Add(def);
                var keyFields = code switch
                {
                    "STREAM_CASE" => ["STREAM", "CASE_NAME"],
                    "GAS_COMPOSITION" => new[] { "CASE", "COMPONENT" },
                    _ => [],
                };
                if (keyFields.Length > 0)
                {
                    var parts = keyFields.Select(f => def.Fields.Single(x => x.Code == f)).ToList();
                    foreach (var part in parts)
                    {
                        part.Update(Text(part.Code), part.Ordinal, isRequired: true);
                    }

                    keys.Add(new RegistryKeyDef(id, EcrCode.Create("PK"), Text("PK"), parts, isPrimary: true, ignoreCase: false, 1, DateTime.UnixEpoch));
                }
            }

            var registryIds = Shapes.ToDictionary(s => s.Code, s => s.Id, StringComparer.Ordinal);
            var list = new List<RegistryEntry>();
            var values = new List<RegistrySnapshotValue>();
            foreach (var e in entries)
            {
                var entry = new RegistryEntry(registryIds[e.Registry], EcrCode.Create(SafeCode(e.Code)), Text(e.Code));
                SetId(entry, e.Id);
                if (e.From is not null || e.To is not null)
                {
                    entry.SetValidity(e.From, e.To);
                }

                list.Add(entry);
                foreach (var (field, raw) in e.Values)
                {
                    var (fieldId, type) = fields[(e.Registry, field)];
                    values.Add(raw switch
                    {
                        null => new(e.Id, fieldId, null, null, null, null, null, null, null),
                        bool b => new(e.Id, fieldId, null, null, null, b, null, null, null),
                        long l when type == CellDataType.Lookup => new(e.Id, fieldId, null, null, null, null, l, null, null),
                        long l => new(e.Id, fieldId, l, null, null, null, null, null, null),
                        string s when type is CellDataType.Decimal or CellDataType.Int
                            => new(e.Id, fieldId, decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture), null, null, null, null, null, null),
                        string s => new(e.Id, fieldId, null, s, null, null, null, null, null),
                        _ => throw new ArgumentException(field),
                    });
                }
            }

            return new RegistrySnapshotSource(defs, keys, list, values);
        }

        // Код запису довідника в базі може мати символи поза EcrCode (кейси FLERT); рушій шукає за ключем, не за кодом — крім COMPONENT.
        private static string SafeCode(string code)
        {
            var safe = new string([.. code.Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_')]);
            return char.IsAsciiLetter(safe[0]) ? safe[..Math.Min(safe.Length, 64)] : ("X" + safe)[..Math.Min(safe.Length + 1, 64)];
        }

        private static void SetId<T>(Entity<T> entity, T id)
            where T : struct, IEquatable<T>
            => typeof(Entity<T>).GetProperty("Id")!.SetValue(entity, id);

        private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
    }

    private sealed class SnapshotLoader(RegistrySnapshotSource source) : IRegistrySnapshotLoader
    {
        public Task<IRegistrySnapshot> LoadAsync(
            IReadOnlyCollection<int> registryDefIds, DateOnly businessDate, DateTime? registryAsOfUtc, CancellationToken ct)
            => Task.FromResult(source.Build(businessDate));

        public Task<IRegistrySnapshotSource> LoadSourceAsync(
            IReadOnlyCollection<int> registryDefIds, DateTime? registryAsOfUtc, CancellationToken ct)
            => Task.FromResult<IRegistrySnapshotSource>(source);
    }
}
