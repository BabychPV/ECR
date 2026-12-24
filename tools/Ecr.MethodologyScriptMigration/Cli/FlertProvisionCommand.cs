// tools/Ecr.MethodologyScriptMigration/Cli/FlertProvisionCommand.cs
using System.Globalization;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.MethodologyScriptMigration.Flaring;
using Ecr.Scripting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.MethodologyScriptMigration.Cli;

/// <summary>
/// ✎ integ-flert-methodologies (DESIGN-pi-composition-methodology v2, етап L2): <c>flert-provision</c> — методології факелів
/// FLERT (<see cref="FlertCatalog"/> з теки ПОЗА git — <c>--catalog</c>, <c>ECR_FLERT_LEGACY_DIR</c>, типово
/// <c>C:\EcrData\flert-legacy</c>; рушій Script, режим Legacy) і суб'єкти розрахунку над джерелом FLERT. Немає теки чи скриптів —
/// відмова з іменем теки й командою генератора, у базу нічого не пишеться. Типово — сухий прогін (усе в транзакції, звіт, відкат); <c>--apply</c> — комміт. Автор — <c>svc-integration</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Ідемпотентно: методологія за кодом, версія — за датою початку й хешем тексту, суб'єкт — за кодом. Наявне не змінюється;
/// версія з тією самою датою, але ІНШИМ текстом — конфлікт, нічого не записано; ✎ fx-flert-fg-new-version: з <c>--new-version</c> (лише FG-суб'єкти каталогу чи названі коди) —
/// НОВА версія від тієї ж дати (номер — найбільший + 1), попередня лишається з текстом і результатами як <c>Deprecated</c>.</item>
/// <item>Текст перевіряється тим самим аналізатором, що й редактор, у ЦІЙ базі (довідники складу, одиниці); дозволена лише
/// діагностика «таблиці <c>rows from</c> немає» — у суб'єкта рядки дає запит джерела, не таблиця шаблону. Решта — відмова.</item>
/// <item>Виходи й ребра читання довідників пише той самий матеріалізатор, що й збереження скрипта; публікація —
/// <see cref="Methodology.PublishVersion"/> з <c>testsPassed</c> лише для тексту з маніфесту паритету
/// (<c>parity-verified.json</c> каталогу: SHA-256 тексту, звіреного <c>FlertParityTests</c> зі старою системою на реальних
/// витягах; тест тримає маніфест рівним скриптам каталогу). Текст поза маніфестом — SKIPPED, не публікується.</item>
/// <item>Суб'єкт із тим самим кодом над ІНШОЮ методологією — конфлікт, нічого не записано. Номер нової версії — найбільший + 1.</item>
/// <item>База старої системи в запитах — <c>--legacy-db</c> (типово <c>ECR</c>; логіну джерела — SELECT на <c>AF_Flarings*</c>,
/// <c>11-install-guide.md</c> п. 2.9).</item>
/// <item>Проєкт <c>DOCVALUE</c> (HSE400) для FG — <c>--hse400-project</c> або єдиний проєкт із документом HSE400.</item>
/// </list>
/// ⚠ Чому не сід: файли <c>Sql/seed/features</c> лише наповнюють тимчасові таблиці текстів (<c>SeedSplitLayoutTests</c>).
/// </remarks>
public static class FlertProvisionCommand
{
    /// <summary>Рядок використання.</summary>
    public const string Usage =
        "  Ecr.MethodologyScriptMigration flert-provision --connection <рядок> [--catalog <тека>] [--data-source FLERT] [--hse400-project <id>] [--legacy-db ECR] [--new-version [КОД,КОД…]] [--apply]   (типово сухий прогін)";

    /// <summary>Причина публікації версій.</summary>
    public const string Reason = "FLERT flaring methodologies ported from legacy AF_Formulas (integ-flert-methodologies, parity FlertParityTests)";

    /// <summary>Розбирає аргументи й виконує.</summary>
    /// <param name="args">Аргументи (перший — назва команди).</param>
    /// <param name="output">Звіт.</param>
    /// <param name="error">Помилки.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        string? connection = null;
        var dataSource = "FLERT";
        int? project = null;
        var apply = false;
        IReadOnlyCollection<string>? newVersion = null;
        string? suffix = null;
        var legacyDb = FlertMethodologies.DefaultLegacyDb;
        string? catalogDirectory = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--connection" when i + 1 < args.Length:
                    connection = args[++i];
                    break;
                case "--catalog" when i + 1 < args.Length:
                    catalogDirectory = args[++i];
                    break;
                case "--data-source" when i + 1 < args.Length:
                    dataSource = args[++i];
                    break;
                case "--hse400-project" when i + 1 < args.Length && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out var id):
                    project = id;
                    i++;
                    break;
                case "--legacy-db" when i + 1 < args.Length && FlertMethodologies.IsLegacyDbName(args[i + 1]):
                    legacyDb = args[++i];   // база старої системи з AF_Flarings* на джерелі FLERT
                    break;
                case "--apply":
                    apply = true;
                    break;
                case "--new-version":   // інший звірений текст від тієї ж дати — нова версія (стара — Deprecated); без кодів — лише FG
                    newVersion = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                        ? args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        : [];
                    break;
                case "--code-suffix" when i + 1 < args.Length:   // лише тести: коди зі спільної тестової бази
                    suffix = args[++i];
                    break;
                default:
                    await error.WriteLineAsync($"Невідомий або неповний параметр: {args[i]}\n{Usage}").ConfigureAwait(false);
                    return MigrationCli.UsageOrEnvironment;
            }
        }

        if (string.IsNullOrWhiteSpace(connection))
        {
            await error.WriteLineAsync("flert-provision потребує --connection.\n" + Usage).ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        FlertCatalog catalog;
        try
        {
            catalog = FlertCatalog.Load(FlertMethodologies.ResolveDirectory(catalogDirectory));
        }
        catch (FlertCatalogMissingException ex)
        {
            await error.WriteLineAsync("flert-provision: REFUSED — nothing written. " + ex.Message).ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        await output.WriteLineAsync($"flert-provision: catalog {catalog.Directory}").ConfigureAwait(false);

        // ✎ fx-calc-subject-followups AC-14: вигаданий каталог (tools/flert/example) на справжній базі опублікував би вигадані
        // скрипти з testsPassed — лише тести (--code-suffix) можуть його провізувати.
        if (catalog.IsFictional && suffix is null)
        {
            await error.WriteLineAsync(
                    $"flert-provision: REFUSED — nothing written. Catalog «{catalog.Directory}» is the FICTIONAL example (\"fictional\": true in "
                    + $"{FlertCatalog.SubjectsFile}): it is for tests only; pass the real catalog (--catalog / {FlertMethodologies.DirectoryVariable}).")
                .ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        await using var provider = SgfProvisionCommand.Build(connection);
        var report = await ProvisionAsync(provider, new FlertProvisionOptions(catalog, dataSource, project, apply, suffix, legacyDb, newVersion), ct).ConfigureAwait(false);
        if (report.Refusal is { } refusal)
        {
            await error.WriteLineAsync("flert-provision: REFUSED — nothing written. " + refusal).ConfigureAwait(false);
            return MigrationCli.UsageOrEnvironment;
        }

        await output.WriteLineAsync(apply ? "flert-provision: APPLIED (committed)." : "flert-provision: DRY RUN — nothing written (rolled back).")
            .ConfigureAwait(false);
        foreach (var line in report.Lines)
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
        }

        await output.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"Created: methodologies {report.Methodologies}, versions {report.Versions}, subjects {report.Subjects}."))
            .ConfigureAwait(false);
        return MigrationCli.Ok;
    }

    /// <summary>Провізія в одній транзакції; без <see cref="FlertProvisionOptions.Apply"/> — відкат.</summary>
    /// <param name="provider">Сервіси (<see cref="SgfProvisionCommand.Build"/>).</param>
    /// <param name="options">Параметри.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<FlertProvisionReport> ProvisionAsync(IServiceProvider provider, FlertProvisionOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(options);
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<EcrDbContext>();

        if (options.Catalog.IsFictional && options.Suffix is null)
        {
            return FlertProvisionReport.Refused($"Catalog «{options.Catalog.Directory}» is the FICTIONAL example: for tests only (AC-14).");
        }

        var source = await db.DataSources.AsNoTracking()
            .Where(s => s.Code == options.DataSource)
            .Select(s => new { s.Id, s.Transport })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (source is null)
        {
            return FlertProvisionReport.Refused($"Data source «{options.DataSource}» not found (ext.DataSource): create the FLERT source first.");
        }

        if (source.Transport != ExternalTransport.Sql)
        {
            return FlertProvisionReport.Refused($"Data source «{options.DataSource}» is {source.Transport}, the FLERT subject queries need Sql.");
        }

        if (!FlertMethodologies.IsLegacyDbName(options.LegacyDb))
        {
            return FlertProvisionReport.Refused($"Legacy database name «{options.LegacyDb}» is not valid (letters, digits, _).");
        }

        var project = options.Hse400Project ?? await Hse400ProjectAsync(db, ct).ConfigureAwait(false);
        if (project is null)
        {
            return FlertProvisionReport.Refused("HSE400 project not found or ambiguous: pass --hse400-project <id> (fuel gas composition, DOCVALUE).");
        }

        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == project, ct).ConfigureAwait(false))
        {
            return FlertProvisionReport.Refused(string.Create(CultureInfo.InvariantCulture, $"Project {project} not found."));
        }

        var userId = await db.Users.AsNoTracking()
            .Where(u => u.UserName == IntegrationActor.UserName)
            .Select(u => u.Id)
            .FirstAsync(ct).ConfigureAwait(false);
        using var author = await services.GetRequiredService<IntegrationActor>().EnterAsync(ct).ConfigureAwait(false);
        var clock = services.GetRequiredService<IClock>();
        var analyzer = services.GetRequiredService<ScriptAnalyzer>();
        var materializer = services.GetRequiredService<ScriptMaterializer>();
        var report = new FlertProvisionReport();
        try
        {
            await services.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
                async tx =>
                {
                    foreach (var subject in options.Catalog.Subjects)
                    {
                        var code = options.Suffix is null ? subject.Code : $"{subject.Code}_{options.Suffix}";
                        var refusal = await ProvisionSubjectAsync(
                                db, analyzer, materializer, clock, report, options.Catalog, subject, code, source.Id, subject.UsesHse400 ? project : null, options.LegacyDb, options.AllowsNewVersion(subject.Code), userId, tx)
                            .ConfigureAwait(false);
                        if (refusal is not null)
                        {
                            report.Refusal = refusal;
                            throw new DryRunRollback();
                        }
                    }

                    if (!options.Apply)
                    {
                        throw new DryRunRollback();
                    }
                },
                ct).ConfigureAwait(false);
        }
        catch (DryRunRollback)
        {
            // Сухий прогін або відмова: транзакцію відкочено навмисно, звіт уже є.
        }

        return report;
    }

    private static async Task<string?> ProvisionSubjectAsync(
        EcrDbContext db,
        ScriptAnalyzer analyzer,
        ScriptMaterializer materializer,
        IClock clock,
        FlertProvisionReport report,
        FlertCatalog catalog,
        FlertSubject subject,
        string code,
        int sourceId,
        int? project,
        string legacyDb,
        bool newVersion,
        int userId,
        CancellationToken ct)
    {
        var methodology = await db.Methodologies.Include(m => m.Versions)
            .FirstOrDefaultAsync(m => m.Code == code, ct).ConfigureAwait(false);

        // ✎ fx-calc-subject-followups AC-10: методологія з тим самим кодом, але чужа (не група FLERT чи не рушій Script) — відмова,
        // як для суб'єкта над іншою методологією: інакше версії факелів дописались би до чужої методології.
        if (methodology is not null
            && (methodology.Group != FlertMethodologies.Group || methodology.Versions.Any(v => v.Engine != MethodologyEngine.Script)))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{code}: methodology {methodology.Id} exists but is not a FLERT Script methodology (group «{methodology.Group}», engines "
                + $"{string.Join("/", methodology.Versions.Select(v => v.Engine).Distinct())}); not changed.");
        }

        if (methodology is null)
        {
            methodology = new Methodology(EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = subject.Name }));
            methodology.SetKind(MethodologyKind.Bespoke);
            methodology.SetGroup(FlertMethodologies.Group);
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            report.Methodologies++;
            report.Lines.Add($"{code}: methodology created");
        }

        foreach (var script in catalog.VersionsOf(subject.Code))
        {
            var hash = ScriptCompiler.Hash(script.Text);
            var same = methodology.Versions.FirstOrDefault(v => v.IsPublished && v.EffectiveFrom == script.EffectiveFrom);
            if (same is not null)
            {
                if (same.ScriptHash is { } existing && existing.AsSpan().SequenceEqual(hash))
                {
                    report.Lines.Add($"{code} from {script.EffectiveFrom:yyyy-MM-dd}: unchanged (version {same.Version})");
                    continue;
                }

                // ✎ fx-flert-fg-new-version (рішення людини 11.12 «нові версії методологій 61/62/64»): інший текст від тієї ж дати —
                // лише явним --new-version, і тоді НОВА версія, а не заміна: стара лишається з текстом і результатами (Deprecated).
                // ✎ огляд #1167 LOW: лише FG-суб'єкти (61/62/64) або явно названі коди — не весь каталог.
                if (!newVersion)
                {
                    return $"{code}: a published version from {script.EffectiveFrom:yyyy-MM-dd} ({same.Version}) has another text; not replaced. "
                           + "Pass --new-version (FG subjects) or --new-version <CODE,…> to publish the parity-verified text as a NEW version "
                           + "from the same date (the old one is kept, Deprecated).";
                }
            }

            // testsPassed — лише за маніфестом паритету: саме цей текст звірено зі старою системою (FlertParityTests); інакше не публікуємо.
            var evidence = catalog.EvidenceFor(script, Convert.ToHexStringLower(hash));
            if (evidence is null)
            {
                report.Lines.Add($"{code} from {script.EffectiveFrom:yyyy-MM-dd}: SKIPPED — text not parity-verified ({Path.Combine(catalog.Directory, FlertCatalog.ManifestFile)})");
                continue;
            }

            var number = NextVersionNumber(methodology);
            var version = new MethodologyVersion(methodology.Id, number, CalculationLevel.Configuration, userId, clock.UtcNow, MethodologyEngine.Script);
            version.SetModes(NumericMode.Legacy, CalendarMode.Actual, TraceLevel.Off);
            methodology.AddVersion(version);

            var analysis = await analyzer.AnalyzeAsync(script.Text, methodology, version, ct).ConfigureAwait(false);
            var blocking = analysis.Diagnostics.Where(d => !IsSubjectRowsTable(d, subject.Code)).ToList();
            if (blocking.Count > 0 || analysis.Compilation.Script is not { } compiled || analysis.Environment is not { } environment)
            {
                return $"{code} from {script.EffectiveFrom:yyyy-MM-dd}: script diagnostics: "
                       + string.Join("; ", blocking.Take(5).Select(d => $"{d.Line}:{d.Column} {d.Code} {d.Message}"));
            }

            version.SetScript(script.Text, hash);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await materializer.MaterializeAsync(version.Id, methodology.Id, compiled, environment, new ScriptMaterializeOptions(Publish: false), ct)
                .ConfigureAwait(false);

            // ✎ fx-calc-subject-recalc-triggers (AC-1): ребра довідників — як при публікації (без них прохід штампів складу не бачив
            // GAS_COMPOSITION/STREAM_CASE версій 195–199 на live).
            await materializer.WriteRegistryUsesAsync(version.Id, methodology.Id, compiled, ct).ConfigureAwait(false);

            // ✎ fx-flert-fg-new-version: попередня версія від тієї ж дати виводиться з обігу ДО публікації (дві опубліковані від однієї
            // дати домен не дає, ФВ-13.3). Текст, виходи й результати погоджених періодів на ній — незмінні; нові прогони беруть
            // лише опубліковані версії, тож старшу номером нову (CalcSubjectEvaluator), а прохід штампів сам ставить відкриті періоди.
            same?.Deprecate();
            methodology.PublishVersion(version, userId, Reason, script.EffectiveFrom, testsPassed: true /* evidence: parity-verified.json */, clock.UtcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            report.Versions++;
            report.Lines.Add(same is null
                ? $"{code} from {script.EffectiveFrom:yyyy-MM-dd}: version {number} published ({compiled.Outputs.Count} outputs; parity: {evidence.Describe()})"
                : $"{code} from {script.EffectiveFrom:yyyy-MM-dd}: NEW version {number} published, version {same.Version} kept as Deprecated "
                  + $"({compiled.Outputs.Count} outputs; parity: {evidence.Describe()})");
        }

        // ✎ fx-calc-subject-followups AC-13: жодної опублікованої версії (усі SKIPPED) — суб'єкт без методики рахувати нічим; відмова.
        if (!methodology.Versions.Any(v => v.IsPublished))
        {
            return $"{code}: no parity-verified version to publish (all SKIPPED, {Path.Combine(catalog.Directory, FlertCatalog.ManifestFile)}); "
                   + "calc subject not created.";
        }

        var existingSubject = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Code == code)
            .Select(s => new { s.MethodologyId, s.SourceQuery })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (existingSubject is not null)
        {
            if (existingSubject.MethodologyId != methodology.Id)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{code}: calc subject exists but points to methodology {existingSubject.MethodologyId}, not {methodology.Id} ({code}); not changed.");
            }

            // Наявний суб'єкт не переписується (його міг правити адміністратор), але розбіжність запиту — видно у звіті.
            report.Lines.Add(existingSubject.SourceQuery == FlertMethodologies.QueryFor(subject, legacyDb)
                ? $"{code}: calc subject exists (not changed)"
                : $"{code}: calc subject exists (not changed) — WARNING: its source query differs from the catalog (--legacy-db {legacyDb}); review it by hand");
            return null;
        }

        var created = new CalcSubject(
            code, subject.Name, sourceId, FlertMethodologies.QueryFor(subject, legacyDb), subject.Key, subject.Date, methodology.Id, subject.Grain, project);
        db.CalcSubjects.Add(created);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // ✎ project-window (етап 4, §7.7): запуск бере проєкт документів із запису на РІК (calc.CalcSubjectSourceProject), а не
        // зі старої колонки — запис на рік проєкту пишеться разом із нею (те саме правило року, що в міграції PW02StreamWindow).
        if (project is { } sourceProject)
        {
            var year = await db.Projects.AsNoTracking()
                .Where(x => x.Id == sourceProject)
                .Select(x => x.Year ?? (short)x.PeriodStart.Year)
                .SingleAsync(ct).ConfigureAwait(false);
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(created.Id, year, sourceProject));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        report.Subjects++;
        report.Lines.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"{code}: calc subject created ({subject.Grain}, key {subject.Key}, date {subject.Date}{(project is { } p ? $", HSE400 project {p}" : string.Empty)})"));
        return null;
    }

    /// <summary>Наступний номер версії: найбільший номер «N.x» методології + 1 (не кількість версій: видалена чернетка не дає дубля).</summary>
    public static string NextVersionNumber(Methodology methodology)
    {
        var max = 0;
        foreach (var version in methodology.Versions)
        {
            var major = version.Version.Split('.')[0];
            if (int.TryParse(major, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > max)
            {
                max = n;
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{max + 1}.0");
    }

    /// <summary>«Таблиці немає» саме для <c>rows from &lt;код суб'єкта&gt;</c>: рядки суб'єкта дає запит джерела.</summary>
    private static bool IsSubjectRowsTable(ScriptDiagnostic diagnostic, string subjectCode)
        => diagnostic.Code == ScriptDiagnosticCodes.UnknownTable
           && diagnostic.Message.Contains($"'{subjectCode}'", StringComparison.Ordinal);

    /// <summary>Єдиний проєкт із документом шаблону HSE400 (свій шаблон документа або основний шаблон проєкту); інакше <c>null</c>.</summary>
    private static async Task<int?> Hse400ProjectAsync(EcrDbContext db, CancellationToken ct)
    {
        var template = await db.Templates.AsNoTracking().Where(t => t.Code == "HSE400").Select(t => (int?)t.Id).FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (template is null)
        {
            return null;
        }

        var byDocument = db.Documents.AsNoTracking().Where(d => d.TemplateId == template).Select(d => d.ProjectId);
        var byProject = from p in db.Projects.AsNoTracking()
                        join v in db.TemplateVersions.AsNoTracking() on p.TemplateVersionId equals v.Id
                        where v.TemplateId == template
                        select p.Id;
        var projects = await byDocument.Union(byProject).Distinct().Take(2).ToListAsync(ct).ConfigureAwait(false);
        return projects.Count == 1 ? projects[0] : null;
    }

    private sealed class DryRunRollback : Exception
    {
        public DryRunRollback()
            : base("dry run")
        {
        }

        public DryRunRollback(string message)
            : base(message)
        {
        }

        public DryRunRollback(string message, Exception inner)
            : base(message, inner)
        {
        }
    }
}

/// <summary>Параметри <c>flert-provision</c>.</summary>
/// <param name="Catalog">Каталог FLERT (тека поза git, <see cref="FlertCatalog.Load"/>).</param>
/// <param name="DataSource">Код джерела FLERT (<c>ext.DataSource</c>).</param>
/// <param name="Hse400Project">Проєкт HSE400; <c>null</c> — знайти єдиний.</param>
/// <param name="Apply">Записати.</param>
/// <param name="Suffix">Лише тести: суфікс кодів методологій і суб'єктів.</param>
/// <param name="LegacyDb">База старої системи з <c>AF_Flarings*</c> (підставляється в запити суб'єктів).</param>
/// <param name="NewVersion">
/// ✎ fx-flert-fg-new-version: для яких кодів каталогу інший звірений текст від дати опублікованої версії — нова версія (стара —
/// Deprecated), а не відмова. <c>null</c> — прапорця немає; порожньо — лише FG-суб'єкти (<see cref="IsFuelGas"/>).
/// </param>
public sealed record FlertProvisionOptions(
    FlertCatalog Catalog,
    string DataSource,
    int? Hse400Project,
    bool Apply,
    string? Suffix = null,
    string LegacyDb = FlertMethodologies.DefaultLegacyDb,
    IReadOnlyCollection<string>? NewVersion = null)
{
    /// <summary>Чи дозволено суб'єкту каталогу нову версію від тієї ж дати.</summary>
    /// <param name="code">Код суб'єкта в каталозі (без тестового суфікса).</param>
    public bool AllowsNewVersion(string code)
        => NewVersion is { } codes && (codes.Count == 0 ? IsFuelGas(code) : codes.Contains(code, StringComparer.Ordinal));

    /// <summary>FG-суб'єкт (паливний газ): сегмент <c>FG</c> у коді (<c>FLERT_CONT_FG</c>, <c>FLERT_INT_FG</c>, <c>FLERT_INT_FG_N2</c>).</summary>
    /// <param name="code">Код суб'єкта.</param>
    public static bool IsFuelGas(string code)
        => code.Split('_').Contains("FG", StringComparer.Ordinal);
}

/// <summary>Звіт <c>flert-provision</c>.</summary>
public sealed class FlertProvisionReport
{
    /// <summary>Рядки звіту.</summary>
    public List<string> Lines { get; } = [];

    /// <summary>Створено методологій.</summary>
    public int Methodologies { get; set; }

    /// <summary>Опубліковано версій.</summary>
    public int Versions { get; set; }

    /// <summary>Створено суб'єктів.</summary>
    public int Subjects { get; set; }

    /// <summary>Чому нічого не записано; <c>null</c> — провізія пройшла.</summary>
    public string? Refusal { get; set; }

    /// <summary>Відмова до транзакції.</summary>
    /// <param name="reason">Причина.</param>
    public static FlertProvisionReport Refused(string reason) => new() { Refusal = reason };
}
