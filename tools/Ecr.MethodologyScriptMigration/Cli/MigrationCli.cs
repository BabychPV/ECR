using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Ports;
using Ecr.Calculations.Scripting.Parity;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Functions;
using Ecr.Expressions.Graph;
using Ecr.Expressions.Parsing;
using Ecr.Infrastructure.Expressions;
using Ecr.Infrastructure.Persistence;
using Ecr.MethodologyScriptMigration.Conversion;
using Ecr.MethodologyScriptMigration.Loading;
using Ecr.Scripting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.MethodologyScriptMigration.Cli;

/// <summary>
/// Команди консолі: розбір аргументів руками (як у <c>tools/Ecr.MethodologyImport</c>) і виконання.
/// Код виходу: 0 — гаразд, 1 — невдалі версії, 2 — запуск/середовище.
/// </summary>
public static class MigrationCli
{
    /// <summary>Усе гаразд.</summary>
    public const int Ok = 0;

    /// <summary>Є невдалі версії (перетворення, запис, пакування).</summary>
    public const int Failures = 1;

    /// <summary>Помилка запуску чи середовища.</summary>
    public const int UsageOrEnvironment = 2;

    /// <summary>Прапорець, що підтверджує: вказана база — копія, а не жива.</summary>
    public const string CopyFlag = "--i-know-this-is-a-copy";

    /// <summary>Слова в імені бази, що дозволяють <c>shadow</c> без <see cref="CopyFlag"/>.</summary>
    private static readonly string[] SafeNameWords = ["copy", "test", "upg", "dev", "stand"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string Usage = """
        Використання:
          Ecr.MethodologyScriptMigration convert --connection <рядок> --out <тека> [--methodology <код>] [--include-drafts] [--full-life]
          Ecr.MethodologyScriptMigration shadow  --connection <рядок> --in <тека> [--i-know-this-is-a-copy]
          Ecr.MethodologyScriptMigration sgf-provision --connection <рядок> [--apply]   (довідники факелів SGF; типово сухий прогін)
          Ecr.MethodologyScriptMigration flert-provision --connection <рядок> [--catalog <тека поза git>] [--data-source FLERT] [--hse400-project <id>] [--legacy-db ECR] [--apply]   (методології й суб'єкти факелів FLERT; типово сухий прогін)
          Ecr.MethodologyScriptMigration pack    --connection <рядок> --in <тека> --out <package.json>
          Ecr.MethodologyScriptMigration parity  --connection <рядок> --out <report.json> [--methodology <код>] [--document <id>] [--allow-unproven] [--eligible-out <ids.json>]
          Ecr.MethodologyScriptMigration parity-cases --connection <рядок> --in <cases.json> --out <report.json> [--eligible-out <f>] [--golden-out <f>] [--golden-all]
          Ecr.MethodologyScriptMigration old-errors --connection <копія> --in <cases.json> --out <errors.json>
          Ecr.MethodologyScriptMigration golden-versions --connection <рядок копії> --in <golden-proposals.json> --as-user <id> [--out <f>]
          Ecr.MethodologyScriptMigration apply   --connection <рядок> --in <package.json> --as-user <id> [--dry-run] [--out <result.json>]
          Ecr.MethodologyScriptMigration switch  --connection <рядок> --in <eligible.json> --engine Script|Formulas --reason <текст> --as-user <id>
          Ecr.MethodologyScriptMigration finalize --connection <рядок копії> --in <finalize-request.json> --as-user <id> [--out <f>]
          Ecr.MethodologyScriptMigration script-version --connection <рядок копії> --from <versionId> --text <ecrs> --golden <proposal.json> --reason <текст> --as-user <id> [--out <f>]
          Ecr.MethodologyScriptMigration applicability --in <чинна.ecrs> --out <нова.ecrs> [--report <звіт.md>]   (b29: when (…) за категоріями; без бази)
          Ecr.MethodologyScriptMigration optimize --connection <рядок, лише читання> --out <тека> [--all-versions]   (каталог антипатернів + old/new тексти)
          Ecr.MethodologyScriptMigration optimize-parity --connection <рядок копії> --out <report.json> [--methodology <код>] [--fuzz 1000] [--seed n] [--cases <f>]… [--texts-out <тека>] [--mutate <вада>]

        convert — для кожної версії рівня Configuration з рушієм Formulas пише <Код>/<Версія>.ecrs і convert-report.json.
        shadow  — записує тексти як тіньові (SetScript) у базу; лише в базу з "copy|test|upg|dev|stand" в імені
                  або з прапорцем --i-know-this-is-a-copy.
        pack    — package.json: код методології, версія, дата чинності, текст, відбиток джерела. Звіряє поточне джерело з
                  відбитком у convert-report.json теки --in: змінилося після convert — версію не пакує.
        parity  — порівнює старий розрахунок із тіньовим скриптом на всіх документах і періодах копії, де версія чинна
                  (нічого не пише в базу): звіт JSON + підсумок у консолі. Версії, яких паритет не довів (жодного порівняного
                  екземпляра чи значення, немає тіньового тексту), перелічує й вважає невдачею, якщо немає --allow-unproven.
                  --eligible-out (D-571): лише за 0 розбіжностей пише перелік ДОВЕДЕНИХ версій (versionIds) для switch; при
                  будь-якій розбіжності файл видаляється, щоб вікно не перемкнуло нічого.
        optimize-parity — вихідний і оптимізований текст (ScriptOptimizer) на ОДНИХ входах тим самим рушієм: усі рядки копії,
                  еталони --cases, ≥ --fuzz згенерованих рядків; побітне порівняння значень, відсутніх аргументів, помилок,
                  відхилень і вибору рядків; покриття й час. Нічого не пише; живі бази (ECR, EcrLandUi, FLERT, EcrLegacyProd)
                  відмовляє. Код 0 — лише 0 розбіжностей.
        apply, switch (D-571) — ЛИШЕ на копії: ті самі обробники, що й ендпоінти script-migration/apply|switch, від імені
                  користувача копії з правом Calculation.Publish (журнал, відбитки, золотий набір). На живій — лише API.
        Коди виходу: 0 — гаразд (parity: 0 розбіжностей); 1 — є невдалі версії (parity: є розбіжності, нічого не порівняно чи є недоведені версії);
                     2 — помилка запуску чи середовища.
        """;

    /// <summary>Виконує команду.</summary>
    /// <param name="args">Аргументи командного рядка.</param>
    /// <param name="output">Стандартний вивід.</param>
    /// <param name="error">Потік помилок.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);
            return UsageOrEnvironment;
        }

        var command = args[0];
        if (command == "old-errors")
        {
            return await OldEngineErrorsCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
        }

        if (command is "parity-cases" or "golden-versions")
        {
            try
            {
                return command == "parity-cases"
                    ? await ReferenceParityCommand.RunAsync(args, output, error, ct).ConfigureAwait(false)
                    : await GoldenVersionsCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException or JsonException)
            {
                await error.WriteLineAsync($"Помилка середовища: {ex.Message}").ConfigureAwait(false);
                return UsageOrEnvironment;
            }
        }

        if (command == "script-version")
        {
            try
            {
                return await ScriptVersionCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException or JsonException)
            {
                await error.WriteLineAsync($"Помилка середовища: {ex.Message}").ConfigureAwait(false);
                return UsageOrEnvironment;
            }
        }

        if (command == "sgf-provision")
        {
            try
            {
                return await SgfProvisionCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or Domain.Abstractions.DomainException)
            {
                await error.WriteLineAsync($"Помилка середовища: {ex.Message}").ConfigureAwait(false);
                return UsageOrEnvironment;
            }
        }

        if (command == "flert-provision")
        {
            try
            {
                return await FlertProvisionCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or Domain.Abstractions.DomainException)
            {
                await error.WriteLineAsync($"Помилка середовища: {ex.Message}").ConfigureAwait(false);
                return UsageOrEnvironment;
            }
        }

        if (command == "applicability")
        {
            try
            {
                return await ApplicabilityCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                await error.WriteLineAsync($"Помилка: {ex.Message}").ConfigureAwait(false);
                return UsageOrEnvironment;
            }
        }

        if (command == "p11242-evidence")
        {
            return await P11242EvidenceCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
        }

        // ✎ ms-script-optimize: каталог і оптимальна форма текстів; доказ паритету «старий ↔ новий текст» на копії.
        if (command is "optimize" or "optimize-parity")
        {
            try
            {
                return command == "optimize"
                    ? await OptimizeCommand.RunAsync(args, output, error, ct).ConfigureAwait(false)
                    : await OptimizeParityCommand.RunAsync(args, output, error, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException)
            {
                await error.WriteLineAsync($"Помилка середовища: {ex.Message}").ConfigureAwait(false);
                return UsageOrEnvironment;
            }
        }

        if (command is "apply" or "switch" or "finalize")
        {
            try
            {
                return await CopyHandlerCommands.RunAsync(command, args, output, error, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException or JsonException)
            {
                await error.WriteLineAsync($"Помилка середовища: {ex.Message}").ConfigureAwait(false);
                return UsageOrEnvironment;
            }
        }

        if (command is not ("convert" or "shadow" or "pack" or "parity"))
        {
            await error.WriteLineAsync($"Невідома команда: {command}").ConfigureAwait(false);
            await error.WriteLineAsync(Usage).ConfigureAwait(false);
            return UsageOrEnvironment;
        }

        var parsed = Options.Parse(command, args, error);
        if (parsed is null)
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);
            return UsageOrEnvironment;
        }

        try
        {
            return command switch
            {
                "convert" => await ConvertAsync(parsed, output, error, ct).ConfigureAwait(false),
                "shadow" => await ShadowAsync(parsed, output, error, ct).ConfigureAwait(false),
                "parity" => await ParityAsync(parsed, output, ct).ConfigureAwait(false),
                _ => await PackAsync(parsed, output, error, ct).ConfigureAwait(false),
            };
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException or UnauthorizedAccessException
                                       or ArgumentException)
        {
            await error.WriteLineAsync($"Помилка середовища: {ex.Message}").ConfigureAwait(false);
            return UsageOrEnvironment;
        }
    }

    // ---- convert ----

    private static async Task<int> ConvertAsync(Options options, TextWriter output, TextWriter error, CancellationToken ct)
    {
        _ = error;
        Directory.CreateDirectory(options.Out!);
        await using var db = CreateContext(options.Connection!, readOnly: true);
        var loader = new VersionSourceLoader(db, CreateFormulaEngine());

        var versions = await loader.ListAsync(options.Methodology, ct).ConfigureAwait(false);
        if (options.Methodology is not null && versions.Count == 0)
        {
            await error.WriteLineAsync($"Методологію «{options.Methodology}» не знайдено або в неї немає версій.").ConfigureAwait(false);
            return UsageOrEnvironment;
        }

        var entries = new List<ReportEntry>();
        foreach (var reference in versions)
        {
            ct.ThrowIfCancellationRequested();
            entries.Add(await ConvertOneAsync(loader, reference, options.Out!, ct, options.IncludeDrafts, options.FullLife).ConfigureAwait(false));
        }

        var report = new ConvertReport(
            entries.Count(e => e.Status == ReportStatus.Converted),
            entries.Count(e => e.Status == ReportStatus.Failed),
            entries.Count(e => e.Status == ReportStatus.Skipped),
            entries);
        await File.WriteAllTextAsync(
                Path.Combine(options.Out!, "convert-report.json"),
                JsonSerializer.Serialize(report, JsonOptions) + "\n",
                new UTF8Encoding(false),
                ct)
            .ConfigureAwait(false);

        await output.WriteLineAsync(
            $"convert: перетворено {report.Converted}, невдало {report.Failed}, пропущено {report.Skipped}. Звіт: convert-report.json").ConfigureAwait(false);
        foreach (var failed in entries.Where(e => e.Status == ReportStatus.Failed))
        {
            await output.WriteLineAsync(
                $"  FAIL {failed.Methodology} {failed.Version}: "
                + string.Join("; ", failed.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Code))).ConfigureAwait(false);
        }

        return report.Failed > 0 ? Failures : Ok;
    }

    private static async Task<ReportEntry> ConvertOneAsync(
        VersionSourceLoader loader, VersionRef reference, string outDirectory, CancellationToken ct, bool includeDrafts = false, bool fullLife = false)
    {
        ReportEntry Skipped(string reason) => new(
            reference.MethodologyCode, reference.Version, reference.VersionId, ReportStatus.Skipped, null, null, reason, []);

        if (reference.Engine == MethodologyEngine.Script)
        {
            return Skipped("already Script");
        }

        // ✎ P-1124-2: --include-drafts — чернетки (Common, «test») теж мають перейти на скрипт без втрат; дата чинності чернетки —
        // умовна (VersionSource.EffectiveFrom за замовчуванням), бібліотеки розв'язуються на неї.
        if (reference.EffectiveFrom is null && !includeDrafts)
        {
            return Skipped("draft without EffectiveFrom");
        }

        var issues = new List<ConversionIssue>();
        string? text = null;
        string? fingerprint = null;
        try
        {
            var loaded = await loader.LoadAsync(reference.VersionId, ct).ConfigureAwait(false);
            if (loaded.Source.IsModuleLevel && loaded.Source.Formulas.Count == 0)
            {
                // MS Етап 7: версії рівня Module конвертуються, але порожній Module (без формул) нічого переносити.
                return Skipped("Level Module");
            }

            issues.AddRange(loaded.Issues);
            fingerprint = Fingerprint.ComputeHex(loaded.Source);
            if (!loaded.HasErrors)
            {
                // ✎ P-1124-2: --full-life — без межі «до наступної версії»: константи з періодами чинності переносяться ВСІ. Витіснена
                // версія рахувала періоди і ПІСЛЯ дати наступної (поки була чинною), і формули беруть значення за датою періоду, а не за
                // межею життя (C08_04_02 V1: k9 0.4 до 2026 і 1 з 2026 — усічений текст давав 0.4 на 202609, збережене — 1).
                var result = ScriptConverter.Convert(fullLife ? loaded.Source with { NextEffectiveFrom = null } : loaded.Source);
                issues.AddRange(result.Issues);
                text = result.Text;
            }
        }
        catch (Exception ex) when (ex is DomainException or InvalidOperationException or DbUpdateException or SqlException)
        {
            issues.Add(new ConversionIssue(IssueSeverity.Error, "loadFailed", ex.Message));
        }

        var path = ScriptFiles.PathOf(outDirectory, reference.MethodologyCode, reference.Version);
        if (text is null || issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return new ReportEntry(
                reference.MethodologyCode, reference.Version, reference.VersionId, ReportStatus.Failed, null, fingerprint, null, issues);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, new UTF8Encoding(false).GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal)), ct)
            .ConfigureAwait(false);
        return new ReportEntry(
            reference.MethodologyCode, reference.Version, reference.VersionId, ReportStatus.Converted,
            ScriptFiles.RelativeName(reference.MethodologyCode, reference.Version), fingerprint, null, issues);
    }

    // ---- shadow ----

    private static async Task<int> ShadowAsync(Options options, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var database = new SqlConnectionStringBuilder(options.Connection).InitialCatalog;
        if (!options.IKnowThisIsACopy && !LooksSafe(database))
        {
            await error.WriteLineAsync(
                $"shadow відмовлено: ім'я бази «{database}» не містить жодного з [{string.Join(", ", SafeNameWords)}]. "
                + $"Якщо це справді копія, додайте {CopyFlag}.").ConfigureAwait(false);
            return UsageOrEnvironment;
        }

        var files = ScriptFiles.Enumerate(options.In!);
        List<VersionRef> versions;
        await using (var listDb = CreateContext(options.Connection!, readOnly: true))
        {
            versions = [.. await new VersionSourceLoader(listDb, CreateFormulaEngine()).ListAsync(null, ct).ConfigureAwait(false)];
        }

        var failed = 0;
        var written = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var reference = ScriptFiles.Find(versions, file);
            if (reference is null)
            {
                failed++;
                await error.WriteLineAsync($"  FAIL {file.RelativeName}: версії в базі не знайдено (або назва неоднозначна).").ConfigureAwait(false);
                continue;
            }

            var text = await File.ReadAllTextAsync(file.FullPath, new UTF8Encoding(false), ct).ConfigureAwait(false);
            try
            {
                await using var db = CreateContext(options.Connection!, readOnly: false);
                var version = await db.MethodologyVersions.FirstAsync(v => v.Id == reference.VersionId, ct).ConfigureAwait(false);
                version.SetScript(text, ScriptCompiler.Hash(text));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                written++;
            }
            catch (Exception ex) when (ex is DomainException or DbUpdateException or InvalidOperationException)
            {
                failed++;
                await error.WriteLineAsync($"  FAIL {file.RelativeName}: {ex.Message}").ConfigureAwait(false);
            }
        }

        await output.WriteLineAsync($"shadow: записано {written}, невдало {failed}.").ConfigureAwait(false);
        return failed > 0 ? Failures : Ok;
    }

    /// <summary>Чи містить ім'я бази одне зі «безпечних» слів (копія, тест, апгрейд, dev, стенд).</summary>
    /// <param name="databaseName">Ім'я бази з рядка підключення.</param>
    public static bool LooksSafe(string? databaseName)
        => !string.IsNullOrEmpty(databaseName)
           && SafeNameWords.Any(w => databaseName.Contains(w, StringComparison.OrdinalIgnoreCase));

    // ---- pack ----

    private static async Task<int> PackAsync(Options options, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var files = ScriptFiles.Enumerate(options.In!);
        await using var db = CreateContext(options.Connection!, readOnly: true);
        var loader = new VersionSourceLoader(db, CreateFormulaEngine());
        var versions = await loader.ListAsync(null, ct).ConfigureAwait(false);

        var entries = new List<PackageEntry>();
        var failed = 0;
        var convertFingerprints = await ReadConvertFingerprintsAsync(options.In!, ct).ConfigureAwait(false);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var reference = ScriptFiles.Find(versions, file);
            if (reference is null)
            {
                failed++;
                await error.WriteLineAsync($"  FAIL {file.RelativeName}: версії в базі не знайдено (або назва неоднозначна).").ConfigureAwait(false);
                continue;
            }

            var text = await File.ReadAllTextAsync(file.FullPath, new UTF8Encoding(false), ct).ConfigureAwait(false);
            var loaded = await loader.LoadAsync(reference.VersionId, ct).ConfigureAwait(false);
            var fingerprint = Fingerprint.ComputeHex(loaded.Source);

            // Текст зроблено з джерела, що було на момент convert. Відбиток у пакеті — поточний; без звірки з convert зміна
            // джерела між convert і pack дала б пакет зі старим текстом і «свіжим» відбитком, який apply пропустить.
            if (convertFingerprints is null
                || !convertFingerprints.TryGetValue(reference.VersionId, out var converted)
                || string.IsNullOrEmpty(converted))
            {
                failed++;
                await error.WriteLineAsync(
                    $"  FAIL {file.RelativeName}: у convert-report.json теки --in немає відбитка цієї версії; "
                    + "без нього не довести, що джерело не змінилося після convert.").ConfigureAwait(false);
                continue;
            }

            if (!string.Equals(converted, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                await error.WriteLineAsync(
                    $"  FAIL {file.RelativeName}: джерело змінилося після convert (відбиток convert {converted}, зараз {fingerprint}); "
                    + "виконайте convert заново.").ConfigureAwait(false);
                continue;
            }

            entries.Add(new PackageEntry(
                reference.MethodologyCode,
                reference.Version,
                reference.EffectiveFrom?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                text,
                fingerprint));
        }

        if (failed > 0)
        {
            await error.WriteLineAsync($"pack: пакет НЕ записано, невдало {failed}.").ConfigureAwait(false);
            return Failures;
        }

        var package = new ScriptPackage(
            ScriptPackage.FormatName,
            ScriptPackage.CurrentVersion,
            [.. entries.OrderBy(e => e.MethodologyCode, StringComparer.Ordinal)
                .ThenBy(e => e.EffectiveFrom, StringComparer.Ordinal)
                .ThenBy(e => e.Version, StringComparer.Ordinal)]);
        var directory = Path.GetDirectoryName(Path.GetFullPath(options.Out!));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(options.Out!, JsonSerializer.Serialize(package, JsonOptions) + "\n", new UTF8Encoding(false), ct)
            .ConfigureAwait(false);
        await output.WriteLineAsync($"pack: у пакеті {package.Entries.Count} версій → {options.Out}").ConfigureAwait(false);
        return Ok;
    }

    /// <summary>Id версії → відбиток джерела з <c>convert-report.json</c> теки; <c>null</c> — звіту немає чи він не читається.</summary>
    private static async Task<Dictionary<int, string?>?> ReadConvertFingerprintsAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, "convert-report.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, new UTF8Encoding(false), ct).ConfigureAwait(false);
            var report = JsonSerializer.Deserialize<ConvertReport>(json, JsonOptions);
            return report?.Versions.GroupBy(v => v.VersionId).ToDictionary(g => g.Key, g => g.First().SourceFingerprint);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- parity ----

    private static async Task<int> ParityAsync(Options options, TextWriter output, CancellationToken ct)
    {
        await using var provider = ParityHost.Build(options.Connection!);
        await using var scope = provider.CreateAsyncScope();
        var report = await scope.ServiceProvider.GetRequiredService<ParityRunner>()
            .RunAsync(options.Methodology, options.Document, ct)
            .ConfigureAwait(false);

        var directory = Path.GetDirectoryName(Path.GetFullPath(options.Out!));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(options.Out!, JsonSerializer.Serialize(report, JsonOptions) + "\n", new UTF8Encoding(false), ct)
            .ConfigureAwait(false);

        await output.WriteLineAsync(
            $"parity: екземплярів таблиць {report.Targets}, рядків {report.RowsCompared}, значень {report.ValuesCompared}, "
            + $"розбіжностей {report.Mismatches.Count}. Звіт: {options.Out}").ConfigureAwait(false);
        foreach (var mismatch in report.Mismatches.Take(20))
        {
            await output.WriteLineAsync(
                $"  {mismatch.MethodologyCode} {mismatch.Version} doc {mismatch.DocumentId} period {mismatch.PeriodKey} "
                + $"table {mismatch.TableInstanceId} row {mismatch.RowKey ?? "-"}: {mismatch.Aspect} old={mismatch.Old ?? "-"} new={mismatch.New ?? "-"}")
                .ConfigureAwait(false);
        }

        if (report.Mismatches.Count > 20)
        {
            await output.WriteLineAsync($"  … ще {report.Mismatches.Count - 20} (повний перелік — у звіті)").ConfigureAwait(false);
        }

        foreach (var unproven in report.UnprovenVersions)
        {
            await output.WriteLineAsync("  НЕДОВЕДЕНО " + unproven).ConfigureAwait(false);
        }

        await WriteEligibleAsync(options, report, output, ct).ConfigureAwait(false);

        if (report.Targets == 0 || report.ValuesCompared == 0)
        {
            // Порожній прогін нічого не доводить: не «гаразд» (навіть без розбіжностей: жодного значення не порівняно).
            await output.WriteLineAsync(
                "parity: НІЧОГО ПОРІВНЮВАТИ — немає версій з тіньовим скриптом на Formulas, чинних у документах з даними "
                + "(або фільтр нічого не знайшов): жодного значення не порівняно.")
                .ConfigureAwait(false);
            return Failures;
        }

        if (report.Mismatches.Count > 0)
        {
            return Failures;
        }

        if (report.UnprovenVersions.Count > 0 && !options.AllowUnproven)
        {
            await output.WriteLineAsync(
                $"parity: розбіжностей немає, але {report.UnprovenVersions.Count} версій паритет не довів (перелік вище). "
                + "Це не доказ збігу; --allow-unproven приймає такий результат свідомо.")
                .ConfigureAwait(false);
            return Failures;
        }

        return Ok;
    }

    /// <summary>
    /// ✎ D-571: перелік доведених версій для <c>script-migration/switch</c>. ⛔ Будь-яка розбіжність будь-якої версії — файл
    /// видаляється (не лишається старий з попереднього прогону): вікно перемикає лише за повністю зеленим прогоном.
    /// </summary>
    private static async Task WriteEligibleAsync(Options options, ParityRunReport report, TextWriter output, CancellationToken ct)
    {
        if (options.EligibleOut is null)
        {
            return;
        }

        var path = Path.GetFullPath(options.EligibleOut);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        if (report.Mismatches.Count > 0 || report.Eligible.Count == 0)
        {
            await output.WriteLineAsync("parity: перелік для перемикання НЕ записано (є розбіжності або нічого не доведено).")
                .ConfigureAwait(false);
            return;
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var eligible = new EligibleList(
            [.. report.Eligible.Select(v => v.VersionId)],
            [.. report.Eligible],
            [.. report.Versions.Where(v => !v.IsProven && !v.IsLibrary)]);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(eligible, JsonOptions) + "\n", new UTF8Encoding(false), ct)
            .ConfigureAwait(false);
        await output.WriteLineAsync($"parity: доведено {eligible.VersionIds.Count} версій → {path}").ConfigureAwait(false);
    }

    // ---- спільне ----

    /// <summary>Контекст бази за рядком підключення.</summary>
    /// <param name="connectionString">Рядок підключення.</param>
    /// <param name="readOnly">Без відстеження змін (лише читання).</param>
    public static EcrDbContext CreateContext(string connectionString, bool readOnly)
    {
        var builder = new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString, o => o.CommandTimeout(600));
        if (readOnly)
        {
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        }

        return new EcrDbContext(builder.Options);
    }

    /// <summary>Справжній рушій формул (потрібен лише для топологічного порядку чернеток).</summary>
    public static IFormulaEngine CreateFormulaEngine()
        => new FormulaEngine(new Parser(), new Evaluator(new FunctionRegistry()), new TopologicalSorter());

    private sealed record Options(
        string? Connection, string? Out, string? In, string? Methodology, bool IKnowThisIsACopy, long? Document = null,
        bool AllowUnproven = false, string? EligibleOut = null, bool IncludeDrafts = false, bool FullLife = false)
    {
        public static Options? Parse(string command, string[] args, TextWriter error)
        {
            string? connection = null;
            string? outPath = null;
            string? inPath = null;
            string? methodology = null;
            var copy = false;
            var allowUnproven = false;
            var includeDrafts = false;
            var fullLife = false;
            string? eligibleOut = null;
            long? document = null;
            for (var i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--connection" when i + 1 < args.Length:
                        connection = args[++i];
                        break;
                    case "--out" when i + 1 < args.Length:
                        outPath = args[++i];
                        break;
                    case "--in" when i + 1 < args.Length:
                        inPath = args[++i];
                        break;
                    case "--methodology" when i + 1 < args.Length && command is "convert" or "parity":
                        methodology = args[++i];
                        break;
                    case "--document" when i + 1 < args.Length && command == "parity":
                        if (!long.TryParse(args[++i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
                        {
                            error.WriteLine($"--document: очікується число, отримано {args[i]}");
                            return null;
                        }

                        document = id;
                        break;
                    case CopyFlag when command == "shadow":
                        copy = true;
                        break;
                    case "--full-life" when command == "convert":
                        fullLife = true;
                        break;
                    case "--include-drafts" when command == "convert":
                        includeDrafts = true;
                        break;
                    case "--allow-unproven" when command == "parity":
                        allowUnproven = true;
                        break;
                    case "--eligible-out" when i + 1 < args.Length && command == "parity":
                        eligibleOut = args[++i];
                        break;
                    default:
                        error.WriteLine($"Невідомий або неповний параметр: {args[i]}");
                        return null;
                }
            }

            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(connection))
            {
                missing.Add("--connection");
            }

            if (command is "convert" or "pack" or "parity" && string.IsNullOrWhiteSpace(outPath))
            {
                missing.Add("--out");
            }

            if (command is "shadow" or "pack" && string.IsNullOrWhiteSpace(inPath))
            {
                missing.Add("--in");
            }

            if (missing.Count > 0)
            {
                error.WriteLine($"{command} потребує: {string.Join(", ", missing)}");
                return null;
            }

            if (command is "shadow" or "pack" && !Directory.Exists(inPath))
            {
                error.WriteLine($"Теку не знайдено: {inPath}");
                return null;
            }

            return new Options(connection, outPath, inPath, methodology, copy, document, allowUnproven, eligibleOut, includeDrafts, fullLife);
        }
    }
}

/// <summary>Стан версії у звіті.</summary>
public enum ReportStatus
{
    /// <summary>Текст згенеровано.</summary>
    Converted,

    /// <summary>Перетворити не вдалося.</summary>
    Failed,

    /// <summary>Пропущено (рівень Module, уже Script, чернетка без дати).</summary>
    Skipped,
}

/// <summary>Запис звіту про одну версію.</summary>
/// <param name="Methodology">Код методології.</param>
/// <param name="Version">Версія.</param>
/// <param name="VersionId">Id версії в базі.</param>
/// <param name="Status">Стан.</param>
/// <param name="File">Файл відносно теки виводу.</param>
/// <param name="SourceFingerprint">Відбиток джерела (SHA-256, hex).</param>
/// <param name="Reason">Причина пропуску.</param>
/// <param name="Issues">Зауваження.</param>
public sealed record ReportEntry(
    string Methodology,
    string Version,
    int VersionId,
    ReportStatus Status,
    string? File,
    string? SourceFingerprint,
    string? Reason,
    IReadOnlyList<ConversionIssue> Issues);

/// <summary>Звіт <c>convert-report.json</c>.</summary>
/// <param name="Converted">Скільки перетворено.</param>
/// <param name="Failed">Скільки невдало.</param>
/// <param name="Skipped">Скільки пропущено.</param>
/// <param name="Versions">Версії.</param>
public sealed record ConvertReport(int Converted, int Failed, int Skipped, IReadOnlyList<ReportEntry> Versions);

/// <summary>Запис пакета: одна версія.</summary>
/// <param name="MethodologyCode">Код методології.</param>
/// <param name="Version">Версія.</param>
/// <param name="EffectiveFrom">Дата чинності.</param>
/// <param name="Text">Текст скрипта.</param>
/// <param name="SourceFingerprint">Відбиток джерела (SHA-256, hex).</param>
public sealed record PackageEntry(
    string MethodologyCode, string Version, string? EffectiveFrom, string Text, string SourceFingerprint);

/// <summary>Пакет <c>package.json</c>.</summary>
/// <param name="Format">Назва формату.</param>
/// <param name="FormatVersion">Версія формату.</param>
/// <param name="Entries">Версії.</param>
public sealed record ScriptPackage(string Format, int FormatVersion, IReadOnlyList<PackageEntry> Entries)
{
    /// <summary>Назва формату.</summary>
    public const string FormatName = "ecr-methodology-script-package";

    /// <summary>Поточна версія формату.</summary>
    public const int CurrentVersion = Ecr.Application.Calculations.Scripting.Migration.Fingerprint.FormatVersion;
}

/// <summary>✎ D-571: перелік доведених паритетом версій для перемикання у вікні.</summary>
/// <param name="VersionIds">Id версій (тіло <c>script-migration/switch</c>).</param>
/// <param name="Proven">Підсумок кожної доведеної версії.</param>
/// <param name="NotProven">Затінені версії, яких не доведено (лишаються на Formulas), з лічильниками.</param>
public sealed record EligibleList(
    IReadOnlyList<int> VersionIds, IReadOnlyList<ParityVersionResult> Proven, IReadOnlyList<ParityVersionResult> NotProven);
