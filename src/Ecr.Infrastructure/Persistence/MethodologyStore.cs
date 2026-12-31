using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IMethodologyStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <param name="db">Контекст бази.</param>
/// <param name="constantCap">
/// Стеля констант однієї версії (<see cref="GetConstantsAsync"/>). Параметр —
/// лише щоб тест міг перевірити відмову на малій стелі; продукт іде через
/// конструктор з одним параметром і бере <see cref="MaxChildren"/>.
/// </param>
public sealed partial class MethodologyStore(EcrDbContext db, int constantCap) : IMethodologyStore, IApprovedResultBindings, IRunSwitchReader
{
    /// <summary>The newest publications of a methodology that one answer carries, each with the text of its differences.</summary>
    private const int MaxPublications = 500;

    private readonly ApprovedBindingSetCache? _approvedSets;

    /// <summary>Store with the approved sets of this process in memory.</summary>
    /// <param name="db">Database context.</param>
    /// <param name="approvedSets">Approved sets already read.</param>
    public MethodologyStore(EcrDbContext db, ApprovedBindingSetCache approvedSets)
        : this(db, MaxChildren)
        => _approvedSets = approvedSets;

    /// <summary>Сховище зі стелею констант за замовчуванням.</summary>
    /// <param name="db">Контекст бази.</param>
    public MethodologyStore(EcrDbContext db)
        : this(db, MaxChildren)
    {
    }

    /// <summary>
    /// Above this number of constants a version is refused (<see cref="GetConstantsAsync"/>), and its read fields are written
    /// anew instead of compared (<see cref="ReplaceScriptReadFieldsAsync"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ No other read here has a limit: the calculation, the publication and the list of what to recalculate are built of
    /// them, and a row cut without a word is a wrong or an old number. Each is one command by the key of a version, a
    /// methodology or a table.
    /// </remarks>
    private const int MaxChildren = 10_000;

    /// <summary>
    /// PR4b: process cache of the calculation's methodology reads, keyed by the methodology revision; <c>null</c> — every
    /// read goes to the database. Used only inside a calculation job (see <see cref="MethodologyReadCache"/>).
    /// </summary>
    public MethodologyReadCache? ReadCache { get; init; }

    private Task<T> CachedAsync<T>(int versionId, string key, Func<Task<T>> load, CancellationToken ct)
        => ReadCache is { } cache ? cache.GetAsync(db, versionId, key, load, ct) : load();

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyVersion>> GetPublishedVersionsAsync(
        int methodologyId, CancellationToken ct)
        => await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => v.MethodologyId == methodologyId
                        && v.Status == TemplateVersionStatus.Published)
            .OrderByDescending(v => v.EffectiveFrom)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MethodologySymbols> GetSymbolsAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        var constants = await db.MethodologyConstants
            .AsNoTracking()
            .Where(c => c.MethodologyVersionId == methodologyVersionId)
            .OrderBy(c => c.Code)
            .Select(c => new MethodologySymbol(c.Code, c.UnitId, c.Category))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var formulas = await db.MethodologyFormulas
            .AsNoTracking()
            .Where(f => f.MethodologyVersionId == methodologyVersionId)
            .OrderBy(f => f.EvaluationOrder)
            .ThenBy(f => f.Id)
            .Select(f => new MethodologySymbol(f.Code, f.OutputUnitId, null))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var arguments = await ArgumentsAsync(methodologyVersionId, ct).ConfigureAwait(false);

        return new MethodologySymbols(constants, formulas, arguments);
    }

    /// <summary>
    /// Аргументи <c>@</c> — коди колонок таблиці, до якої прив'язана методологія.
    /// </summary>
    /// <remarks>
    /// ⛔ Шлях довгий і не скорочується: версія → методологія → активні
    /// прив'язки (<c>cfg.CalculationBinding</c>) → таблиці → колонки. Коротшого
    /// немає, бо аргумент — це не властивість методології, а КОНТРАКТ між нею і
    /// таблицею, на якій її запускають (<c>D-69</c>).
    ///
    /// ⚠ Порожній результат — не помилка: методологія без активної прив'язки
    /// справді не має аргументів, які можна назвати. Вигадати їх зі списку
    /// виходів означало б підказувати імена, яких у рядку джерела немає.
    /// </remarks>
    private async Task<IReadOnlyList<MethodologySymbol>> ArgumentsAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        var methodologyId = await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => v.Id == methodologyVersionId)
            .Select(v => (int?)v.MethodologyId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (methodologyId is not { } id)
        {
            return [];
        }

        var tableIds = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.MethodologyId == id && b.IsActive)
            .Select(b => b.TableDefId)
            .Distinct()
            .OrderBy(tableId => tableId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (tableIds.Count == 0)
        {
            return [];
        }

        // Each name once: a year template repeats its columns in every table (20,123 columns, 864 names).
        var columns = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => tableIds.Contains(c.TableDefId) && !c.IsDeleted)
            .Select(c => new { c.Code, c.UnitId, c.DataType })
            .Distinct()
            .OrderBy(c => c.Code)
            .ThenBy(c => c.UnitId)
            .ThenBy(c => c.DataType)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return columns.ConvertAll(c => new MethodologySymbol(c.Code, c.UnitId, c.DataType.ToString()));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyRule>> GetRulesAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyRules
            .AsNoTracking()
            .Where(r => r.MethodologyVersionId == methodologyVersionId && r.IsActive)

            // Порядок за Priority — це і є правило «перший збіг виграє»
            // (ФВ-13.4). Сортувати в пам'яті означало б покластися на те, що
            // база поверне рядки як їй зручно.
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyFormula>> GetFormulasAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyFormulas
            .Where(f => f.MethodologyVersionId == methodologyVersionId)
            .OrderBy(f => f.EvaluationOrder)
            .ThenBy(f => f.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Стеля не обрізає мовчки — вона відмовляє. З аудиту P1 прогін читає
    /// константи ВСІЄЇ версії цим запитом і вибирає кандидата в пам'яті, тож
    /// обрізаний хвіст означав би, що частина констант «не існує»: формула
    /// тихо читала б <c>#REF</c>, і причину не було б видно ніде. Раніше
    /// стеля стояла на один код (<c>ConstantStore</c>) і такого ризику не
    /// несла. Читаємо <c>стеля + 1</c>: зайвий рядок і є доказом переповнення.
    /// </remarks>
    public async Task<IReadOnlyList<MethodologyConstant>> GetConstantsAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        var constants = await db.MethodologyConstants
            .AsNoTracking()
            .Where(c => c.MethodologyVersionId == methodologyVersionId)
            .OrderBy(c => c.Code)
            .ThenBy(c => c.Id)
            .Take(constantCap + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (constants.Count > constantCap)
        {
            throw new Domain.Abstractions.DomainException(
                "ECR-CALC-0422",
                $"Methodology version {methodologyVersionId} has more than {constantCap} constants: "
                + "they cannot all be read, and a constant left out would silently evaluate to #REF.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.constantsOverCap",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["cap"] = constantCap.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        return constants;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Версія бібліотеки добирається тим самим правилом, що й будь-яка інша:
    /// остання опублікована з <c>EffectiveFrom ≤ дата</c> (ФВ-9.3). Двох
    /// запитів це не варте, але одного — так: інакше перерахунок за минулий рік
    /// узяв би сьогоднішню редакцію <c>Common</c>, і 265 посилань корпусу
    /// порахували б інші числа, ніж рік тому.
    /// </remarks>
    public Task<IReadOnlyList<MethodologyLibrary>> ResolveImportsAsync(
        int methodologyVersionId, DateOnly onDate, CancellationToken ct)
        => CachedAsync(
            methodologyVersionId,
            FormattableString.Invariant($"imports|{methodologyVersionId}|{onDate:yyyy-MM-dd}"),
            () => ReadImportsAsync(methodologyVersionId, onDate, ct),
            ct);

    private async Task<IReadOnlyList<MethodologyLibrary>> ReadImportsAsync(
        int methodologyVersionId, DateOnly onDate, CancellationToken ct)
    {
        // PR5 AC-7: the imports and the library versions are read once per job (a whole-document press calculates every
        // month in one job); only the choice of the version effective on the month's date is per month, in memory.
        var imported = await CalculationJobCache.SharedReadAsync(
                FormattableString.Invariant($"imports-of:{methodologyVersionId}"),
                async () => (IReadOnlyList<(int Id, string Code)>)(await db.MethodologyImports
                    .AsNoTracking()
                    .Where(i => i.MethodologyVersionId == methodologyVersionId)
                    .Join(
                        db.Methodologies.AsNoTracking(),
                        i => i.ImportedMethodologyId,
                        m => m.Id,
                        (i, m) => new { m.Id, m.Code })
                    .OrderBy(x => x.Code)
                    .ToListAsync(ct)
                    .ConfigureAwait(false)).ConvertAll(x => (x.Id, x.Code)),
                ct)
            .ConfigureAwait(false);

        if (imported.Count == 0)
        {
            return [];
        }

        var ids = imported.Select(x => x.Id).Order().ToList();
        var allVersions = await CalculationJobCache.SharedReadAsync(
                "import-versions:" + string.Join(',', ids),
                () => LibraryVersionsAsync(ids, ct),
                ct)
            .ConfigureAwait(false);

        var effective = EffectiveLibraries(allVersions, onDate);

        var versionIds = effective.Values.Order().ToList();

        var byVersion = await CalculationJobCache.SharedReadAsync(
                "import-formulas:" + string.Join(',', versionIds),
                async () => (IReadOnlyDictionary<int, IReadOnlyList<string>>)(await db.MethodologyFormulas
                        .AsNoTracking()
                        .Where(f => versionIds.Contains(f.MethodologyVersionId))
                        .OrderBy(f => f.MethodologyVersionId)
                        .ThenBy(f => f.Id)
                        .Select(f => new { f.MethodologyVersionId, f.Code })
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    .GroupBy(f => f.MethodologyVersionId)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(f => f.Code).ToList()),
                ct)
            .ConfigureAwait(false);

        return [.. imported.Select(x =>
        {
            var versionId = effective.TryGetValue(x.Id, out var found) ? found : (int?)null;

            return new MethodologyLibrary(
                x.Id,
                x.Code,
                versionId,
                versionId is { } id && byVersion.TryGetValue(id, out var codes) ? codes : []);
        })];
    }

    /// <summary>Which version of each library is in effect on the date; a library without one is absent.</summary>
    private static Dictionary<int, int> EffectiveLibraries(IReadOnlyList<LibraryVersion> allVersions, DateOnly onDate)
    {
        // ⚠ Deprecated теж бере участь: версія, виведена з обігу, лишається
        // чинною для періодів, які вона рахувала, — так само, як у
        // `Methodology.VersionOn`. Два різні правила вибору версії розійшлися б
        // на першому ж перерахунку минулого періоду.
        IReadOnlyList<LibraryVersion> versions = [.. allVersions.Where(v => v.EffectiveFrom <= onDate)];

        // ⛔ Правило вибору — те саме, що в `Methodology.VersionOn` і
        // `MethodologyResolver`, і задане воно один раз у домені. Тут стояло
        // `OrderByDescending(v => v.EffectiveFrom).First()`, тобто третя копія
        // того самого дефекту: за рівних дат вигравав перший рядок вибірки
        // (`H-24d-4`).
        return versions
            .GroupBy(v => v.MethodologyId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(
                        v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id),
                        MethodologyVersionKey.Currency)
                      .First().Id);
    }

    /// <summary>Published/deprecated dated versions of the libraries, newest first.</summary>
    private async Task<IReadOnlyList<LibraryVersion>> LibraryVersionsAsync(List<int> ids, CancellationToken ct)
        => (await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => ids.Contains(v.MethodologyId)
                        && v.EffectiveFrom != null
                        && (v.Status == TemplateVersionStatus.Published
                            || v.Status == TemplateVersionStatus.Deprecated))
            .OrderByDescending(v => v.EffectiveFrom)
            // ⛔ `Version` у проєкції обов'язковий: без нього правило вибору
            // нижче не має чим розрізнити дві версії від однієї дати, і
            // відповідь визначав би порядок рядків.
            .Select(v => new { v.Id, v.MethodologyId, v.EffectiveFrom, v.Version })
            .ToListAsync(ct)
            .ConfigureAwait(false))
            .ConvertAll(v => new LibraryVersion(v.Id, v.MethodologyId, v.EffectiveFrom, v.Version));

    private sealed record LibraryVersion(int Id, int MethodologyId, DateOnly? EffectiveFrom, string Version);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Зміни лише готуються; записує їх <c>IUnitOfWork</c> у тій самій
    /// транзакції, що й публікацію. Окремий <c>SaveChanges</c> тут означав би,
    /// що ребра графа можуть уціліти після відкоченої публікації.
    /// </remarks>
    public async Task ReplaceDependenciesAsync(
        int fromMethodologyId, IReadOnlyCollection<int> toMethodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(toMethodologyIds);

        var existing = await db.MethodologyDependencies
            .Where(d => d.FromMethodologyId == fromMethodologyId)
            .OrderBy(d => d.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var wanted = new HashSet<int>(toMethodologyIds);

        db.MethodologyDependencies.RemoveRange(
            existing.Where(d => !wanted.Contains(d.ToMethodologyId)));

        var present = existing.Select(d => d.ToMethodologyId).ToHashSet();

        foreach (var target in wanted.Where(t => !present.Contains(t)))
        {
            db.MethodologyDependencies.Add(new MethodologyDependency(fromMethodologyId, target));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MethodologySubstance>> GetSubstancesAsync(
        int methodologyVersionId, CancellationToken ct)
        => CachedAsync(
            methodologyVersionId,
            FormattableString.Invariant($"substances|{methodologyVersionId}"), () => ReadSubstancesAsync(methodologyVersionId, ct), ct);

    private async Task<IReadOnlyList<MethodologySubstance>> ReadSubstancesAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologySubstances
            .AsNoTracking()
            .Where(s => s.MethodologyVersionId == methodologyVersionId)
            .OrderBy(s => s.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, string>> GetSubstanceCodesAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        var pairs = await db.MethodologySubstances
            .AsNoTracking()
            .Where(s => s.MethodologyVersionId == methodologyVersionId)
            .Join(
                db.RegistryEntries.AsNoTracking(),
                s => s.SubstanceEntryId,
                e => e.Id,
                (s, e) => new { s.SubstanceEntryId, e.Code, e.RegistryDefId })
            .OrderBy(p => p.SubstanceEntryId)
            .TagWith(RegistryReadTags.SubstanceCodes)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ Код запису довідника (`EcrCode`) мусить починатися з літери, тож числовий код речовини
        // (301, 1325) не може бути `RegistryEntry.Code`: у довіднику він лежить у полі з роллю substance.code,
        // а код запису — `E301` (так само, як LAND_WASTE_SUBSTANCE). Суфікс форми B `{ключ}_301`
        // береться з поля; немає поля чи значення — код запису (як було).
        var entryIds = pairs.Select(p => p.SubstanceEntryId).Distinct().ToList();
        var registryIds = pairs.Select(p => p.RegistryDefId).Distinct().ToList();
        var fieldIds = await db.RegistryFieldDefs
            .AsNoTracking()
            .Where(f => registryIds.Contains(f.RegistryDefId) && f.SystemRole == RegistryFieldRoles.SubstanceCode)
            .Select(f => f.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var fromField = new Dictionary<long, string>();
        if (fieldIds.Count > 0)
        {
            var values = await IdPortions.ReadAsync(
                    entryIds,
                    portion => db.RegistryValues
                        .AsNoTracking()
                        .Where(v => portion.Contains(v.RegistryEntryId) && fieldIds.Contains(v.RegistryFieldDefId))
                        .Select(v => new { v.RegistryEntryId, v.ValueString, v.ValueNumeric })
                        .TagWith(RegistryReadTags.SubstanceCodes),
                    ct)
                .ConfigureAwait(false);

            foreach (var value in values)
            {
                var text = !string.IsNullOrWhiteSpace(value.ValueString)
                    ? value.ValueString.Trim()
                    : value.ValueNumeric?.ToString("0.#########", System.Globalization.CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(text))
                {
                    fromField[value.RegistryEntryId] = text;
                }
            }
        }

        return pairs
            .GroupBy(p => p.SubstanceEntryId)
            .ToDictionary(g => g.Key, g => fromField.TryGetValue(g.Key, out var field) ? field : g.First().Code);
    }

    /// <inheritdoc />
    public Task<MethodologyScript?> GetScriptAsync(int methodologyVersionId, CancellationToken ct)
        => CachedAsync(methodologyVersionId, FormattableString.Invariant($"script|{methodologyVersionId}"), () => ReadScriptAsync(methodologyVersionId, ct), ct);

    private async Task<MethodologyScript?> ReadScriptAsync(int methodologyVersionId, CancellationToken ct)
    {
        var row = await (
                from v in db.MethodologyVersions.AsNoTracking()
                join m in db.Methodologies.AsNoTracking() on v.MethodologyId equals m.Id
                where v.Id == methodologyVersionId
                select new
                {
                    v.ScriptText,
                    v.ScriptHash,
                    v.Engine,
                    v.NumericMode,
                    m.Kind,
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is { ScriptText: { Length: > 0 } text }
            ? new MethodologyScript(
                text, row.ScriptHash, row.Engine, row.Kind == MethodologyKind.Library, row.NumericMode)
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, MethodologyScript>> GetScriptsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyVersionIds);
        if (methodologyVersionIds.Count == 0)
        {
            return new Dictionary<int, MethodologyScript>();
        }

        var ids = methodologyVersionIds.Distinct().ToList();
        var rows = await (
                from v in db.MethodologyVersions.AsNoTracking()
                join m in db.Methodologies.AsNoTracking() on v.MethodologyId equals m.Id
                where ids.Contains(v.Id)
                select new { v.Id, v.ScriptText, v.ScriptHash, v.Engine, v.NumericMode, m.Kind })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Where(r => r.ScriptText is { Length: > 0 })
            .ToDictionary(
                r => r.Id,
                r => new MethodologyScript(r.ScriptText!, r.ScriptHash, r.Engine, r.Kind == MethodologyKind.Library, r.NumericMode));
    }

    /// <inheritdoc />
    public async Task ReplaceScriptReadTablesAsync(
        int versionId, IReadOnlyList<string> tableCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableCodes);

        var existing = await db.MethodologyReadTables
            .Where(t => t.MethodologyVersionId == versionId)
            .OrderBy(t => t.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Регістр не розрізняється: SQL-порівняння за замовчуванням нечутливе, а `UQ_MethodologyReadTable`
        // відхилив би «T3_00» і «t3_00» як дубль.
        var wanted = tableCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        db.MethodologyReadTables.RemoveRange(
            existing.Where(e => !wanted.Contains(e.TableCode, StringComparer.OrdinalIgnoreCase)));

        foreach (var code in wanted.Where(
                     w => !existing.Any(e => string.Equals(e.TableCode, w, StringComparison.OrdinalIgnoreCase))))
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(versionId, code));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Службовий рядок <see cref="MethodologyReadField.RecordedMarker"/> пишеться завжди: версія, що не читає жодного поля,
    /// відрізняється від версії без запису (її прохід читача вважає читачем усього).
    /// </remarks>
    public async Task ReplaceScriptReadFieldsAsync(
        int versionId, IReadOnlyList<Ecr.Application.Calculations.Scripting.ScriptReadField> fields, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var existing = await db.MethodologyReadFields
            .Where(f => f.MethodologyVersionId == versionId)
            .OrderBy(f => f.Id)
            .Take(MaxChildren + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var wanted = fields
            .Where(f => !string.IsNullOrWhiteSpace(f.FieldCode))
            .GroupBy(f => f.FieldCode.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Code: g.Key, OtherMonths: g.Any(f => f.OtherMonths), Conditional: g.All(f => f.IsConditional),
                Guard: g.All(f => f.IsConditional) ? g.Select(f => f.Guard).FirstOrDefault(x => x is not null) : null))
            .Prepend((Code: MethodologyReadField.RecordedMarker, OtherMonths: false, Conditional: true,
                Guard: fields.FirstOrDefault(f => f.FieldCode.Length == 0)?.Guard))
            .ToList();

        // ✎ Огляд b9, п. 4: рядків понад стелю — частковий перелік дав би вставку поля, що вже лежить за стелею
        // (UQ_MethodologyReadField). Тоді — видалення всього переліку версії одним оператором і вставка заново.
        if (existing.Count > MaxChildren)
        {
            foreach (var row in existing)
            {
                db.Entry(row).State = EntityState.Detached;
            }

            await db.MethodologyReadFields
                .Where(f => f.MethodologyVersionId == versionId)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
            foreach (var (code, otherMonths, conditional, guard) in wanted)
            {
                db.MethodologyReadFields.Add(new MethodologyReadField(versionId, code, otherMonths).WithConditional(conditional).WithGuard(guard));
            }

            return;
        }

        db.MethodologyReadFields.RemoveRange(existing.Where(e => !wanted.Exists(
            w => string.Equals(w.Code, e.FieldCode, StringComparison.OrdinalIgnoreCase) && w.OtherMonths == e.OtherMonths)));

        // ✎ integ-ms-script-rules: ознака «читається не на кожному шляху» оновлюється на місці (той самий рядок поля).
        foreach (var row in existing)
        {
            var match = wanted.Find(w => string.Equals(w.Code, row.FieldCode, StringComparison.OrdinalIgnoreCase) && w.OtherMonths == row.OtherMonths);
            if (match.Code is not null && row.IsConditional != match.Conditional)
            {
                row.WithConditional(match.Conditional);
            }

            if (match.Code is not null && !string.Equals(row.Guard, match.Guard, StringComparison.Ordinal))
            {
                row.WithGuard(match.Guard);
            }
        }

        foreach (var (code, otherMonths, conditional, guard) in wanted.Where(w => !existing.Exists(
                     e => string.Equals(e.FieldCode, w.Code, StringComparison.OrdinalIgnoreCase) && e.OtherMonths == w.OtherMonths)))
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(versionId, code, otherMonths).WithConditional(conditional).WithGuard(guard));
        }
    }

    /// <inheritdoc />
    public async Task<bool> ReplaceDerivedRulesAsync(
        int versionId, IReadOnlyList<MethodologyRule> rules, string? unrecognizedCondition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var existing = await db.MethodologyRules
            .Where(r => r.MethodologyVersionId == versionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (existing.Exists(r => !r.IsDerived))
        {
            return false;
        }

        var version = await db.MethodologyVersions.FirstOrDefaultAsync(v => v.Id == versionId, ct).ConfigureAwait(false);
        version?.SetUnrecognizedCondition(rules.Count == 0 ? unrecognizedCondition : null);

        // Той самий набір (код, предикат, текст, пріоритет) — нічого не чіпаємо: повторна публікація не міняє Id правил.
        static string Key(MethodologyRule r) => $"{r.Code}\u001f{r.MatchJson}\u001f{r.ConditionText}\u001f{r.Priority}";
        if (existing.Count == rules.Count
            && existing.Select(Key).Order(StringComparer.Ordinal).SequenceEqual(rules.Select(Key).Order(StringComparer.Ordinal)))
        {
            return true;
        }

        // UQ_MethodologyRule (версія, код): EF упорядковує видалення раніше за вставку того самого унікального ключа.
        db.MethodologyRules.RemoveRange(existing);
        db.MethodologyRules.AddRange(rules);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScriptVersionSource>> GetScriptVersionsWithoutRulesAsync(int max, CancellationToken ct)
        => await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => v.Engine == MethodologyEngine.Script
                        && v.ScriptText != null
                        && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        && v.UnrecognizedCondition == null
                        && !db.MethodologyRules.Any(r => r.MethodologyVersionId == v.Id))
            .OrderBy(v => v.Id)
            .Take(max)
            .Select(v => new ScriptVersionSource(
                v.Id,
                v.MethodologyId,
                v.ScriptText!,
                v.NumericMode,
                db.Methodologies.Any(m => m.Id == v.MethodologyId && m.Kind == MethodologyKind.Library)))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task ReplaceScriptOutputsAsync(
        int versionId, IReadOnlyList<ScriptOutputRow> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var existing = await db.MethodologyOutputs
            .Where(o => o.MethodologyVersionId == versionId)
            .OrderBy(o => o.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var wanted = rows
            .GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        // Рядок, у якого змінилося хоч щось (код — теж, регістр включно), замінюється цілком: сутність
        // ззовні незмінна, а нічого не змінилося — рядок лишається як є.
        foreach (var old in existing)
        {
            var next = wanted.FirstOrDefault(w => string.Equals(w.Code, old.Code, StringComparison.OrdinalIgnoreCase));
            if (next is null
                || !string.Equals(next.Code, old.Code, StringComparison.Ordinal)
                || next.UnitId != old.UnitId
                || next.Ordinal != old.Ordinal
                || next.IsPerSubstance != old.IsPerSubstance)
            {
                db.MethodologyOutputs.Remove(old);
            }
        }

        foreach (var row in wanted)
        {
            var kept = existing.Any(o =>
                string.Equals(o.Code, row.Code, StringComparison.Ordinal)
                && o.UnitId == row.UnitId
                && o.Ordinal == row.Ordinal
                && o.IsPerSubstance == row.IsPerSubstance);
            if (kept)
            {
                continue;
            }

            var output = new MethodologyOutput(
                versionId, Ecr.Domain.ValueObjects.EcrCode.Create(row.Code), row.UnitId, row.Ordinal);
            output.SetPerSubstance(row.IsPerSubstance);
            db.MethodologyOutputs.Add(output);
        }
    }

    /// <inheritdoc />
    public async Task ReplaceScriptSubstancesAsync(
        int versionId, IReadOnlyList<long> substanceEntryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(substanceEntryIds);

        var existing = await db.MethodologySubstances
            .Where(s => s.MethodologyVersionId == versionId)
            .OrderBy(s => s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var wanted = substanceEntryIds.Distinct().Select((id, index) => (Id: id, Ordinal: index + 1)).ToList();

        foreach (var old in existing)
        {
            if (!wanted.Any(w => w.Id == old.SubstanceEntryId && w.Ordinal == old.Ordinal))
            {
                db.MethodologySubstances.Remove(old);
            }
        }

        foreach (var (id, ordinal) in wanted)
        {
            if (!existing.Any(s => s.SubstanceEntryId == id && s.Ordinal == ordinal))
            {
                db.MethodologySubstances.Add(new MethodologySubstance(versionId, id, ordinal));
            }
        }
    }

    /// <inheritdoc />
    public async Task ReplaceScriptImportsAsync(
        int versionId, IReadOnlyList<int> importedMethodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(importedMethodologyIds);

        var ownerMethodologyId = await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => v.Id == versionId)
            .Select(v => (int?)v.MethodologyId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (ownerMethodologyId is not { } owner)
        {
            return;
        }

        var existing = await db.MethodologyImports
            .Where(i => i.MethodologyVersionId == versionId)
            .OrderBy(i => i.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var wanted = importedMethodologyIds.Distinct().ToList();
        db.MethodologyImports.RemoveRange(existing.Where(i => !wanted.Contains(i.ImportedMethodologyId)));

        foreach (var id in wanted.Where(w => !existing.Any(i => i.ImportedMethodologyId == w)))
        {
            db.MethodologyImports.Add(new MethodologyImport(versionId, id, owner));
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubstanceCandidate>> FindSubstanceCandidatesAsync(
        IReadOnlyCollection<string> codes, int methodologyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);

        var wanted = codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var result = new List<(string Code, long EntryId)>();
        if (wanted.Count == 0)
        {
            return [];
        }

        // Довідники речовин — ті, що мають поле з роллю substance.code (так само, як у GetSubstanceCodesAsync).
        var fields = await db.RegistryFieldDefs
            .AsNoTracking()
            .Where(f => f.SystemRole == RegistryFieldRoles.SubstanceCode)
            .Select(f => new { f.Id, f.RegistryDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (fields.Count == 0)
        {
            return [];
        }

        var registryIds = fields.Select(f => f.RegistryDefId).Distinct().ToList();
        var fieldIds = fields.Select(f => f.Id).ToList();

        var byField = await (
                from v in db.RegistryValues.AsNoTracking()
                join e in db.RegistryEntries.AsNoTracking() on v.RegistryEntryId equals e.Id
                where fieldIds.Contains(v.RegistryFieldDefId) && !e.IsDeleted
                orderby e.Id, v.Id
                select new { e.Id, v.ValueString, v.ValueNumeric })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var row in byField.OrderBy(r => r.Id))
        {
            var text = !string.IsNullOrWhiteSpace(row.ValueString)
                ? row.ValueString.Trim()
                : row.ValueNumeric?.ToString("0.#########", System.Globalization.CultureInfo.InvariantCulture);
            var key = text is null ? null : wanted.FirstOrDefault(w => string.Equals(w, text, StringComparison.OrdinalIgnoreCase));
            if (key is not null && !result.Contains((key, row.Id)))
            {
                result.Add((key, row.Id));
            }
        }

        // Код запису — лише для кодів, яких за полем немає (як і раніше: «333» за полем не змішується з записом «333»).
        var missing = wanted.Where(w => !result.Any(r => string.Equals(r.Code, w, StringComparison.OrdinalIgnoreCase))).ToList();
        if (missing.Count > 0)
        {
            var byCode = await db.RegistryEntries
                .AsNoTracking()
                .Where(e => registryIds.Contains(e.RegistryDefId) && !e.IsDeleted && missing.Contains(e.Code))
                .Select(e => new { e.Id, e.Code })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            foreach (var row in byCode.OrderBy(r => r.Id))
            {
                result.Add((missing.First(m => string.Equals(m, row.Code, StringComparison.OrdinalIgnoreCase)), row.Id));
            }
        }

        if (result.Count == 0)
        {
            return [];
        }

        var entryIds = result.Select(r => r.EntryId).Distinct().ToList();
        var entries = await (
                from e in db.RegistryEntries.AsNoTracking()
                join d in db.RegistryDefs.AsNoTracking() on e.RegistryDefId equals d.Id
                where entryIds.Contains(e.Id)
                select new { e.Id, e.Code, e.RegistryDefId, Registry = d.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ c11-10: довідники, які методологія вже вживає (речовини будь-якої її версії), — бажаний вибір між кандидатами.
        var used = await (
                from s in db.MethodologySubstances.AsNoTracking()
                join v in db.MethodologyVersions.AsNoTracking() on s.MethodologyVersionId equals v.Id
                join e in db.RegistryEntries.AsNoTracking() on s.SubstanceEntryId equals e.Id
                where v.MethodologyId == methodologyId
                select e.RegistryDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var byId = entries.ToDictionary(e => e.Id);
        return
        [
            .. result
                .Where(r => byId.ContainsKey(r.EntryId))
                .Select(r => new SubstanceCandidate(
                    r.Code,
                    r.EntryId,
                    byId[r.EntryId].Code,
                    byId[r.EntryId].Registry,
                    used.Contains(byId[r.EntryId].RegistryDefId)))
                .OrderBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.EntryId),
        ];
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LiveTable>> FindLiveTablesByCodeAsync(
        string tableCode, string? templateCode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableCode);

        return LiveTablesAsync(db.TableDefs.Where(t => t.Code == tableCode), templateCode, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LiveTable>> FindLiveTablesByCodesAsync(IReadOnlyCollection<string> tableCodes, CancellationToken ct)
        => tableCodes.Count == 0
            ? []
            : await LiveTablesAsync(db.TableDefs.Where(t => tableCodes.Contains(t.Code)), templateCode: null, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<LiveTable>> LiveTablesAsync(
        IQueryable<Domain.Entities.Configuration.TableDef> named, string? templateCode, CancellationToken ct)
    {
        var candidates = await (
                from table in named.AsNoTracking()
                where !table.IsDeleted
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where !sheet.IsDeleted
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                where version.Status == TemplateVersionStatus.Published
                join template in db.Templates.AsNoTracking() on version.TemplateId equals template.Id
                where templateCode == null || template.Code == templateCode
                orderby table.Id
                select new
                {
                    TableDefId = table.Id,
                    TableCode = table.Code,
                    VersionId = version.Id,
                    TemplateId = template.Id,
                    TemplateCode = template.Code,
                    version.Layout,
                    table.LayoutKind,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // «Жива» версія шаблону — остання опублікована (так само, як ListLiveTableDefIdsAsync).
        var templateIds = candidates.Select(c => c.TemplateId).Distinct().ToList();
        if (templateIds.Count == 0)
        {
            return [];
        }

        var published = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => templateIds.Contains(v.TemplateId) && v.Status == TemplateVersionStatus.Published)
            .Select(v => new { v.Id, v.TemplateId, v.PublishedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var latest = published
            .GroupBy(v => v.TemplateId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).First().Id);

        var live = candidates
            .Where(c => latest.TryGetValue(c.TemplateId, out var id) && id == c.VersionId)
            .OrderBy(c => c.TemplateCode, StringComparer.Ordinal)
            .ThenBy(c => c.TableDefId)
            .ToList();
        if (live.Count == 0)
        {
            return [];
        }

        var tableIds = live.Select(l => l.TableDefId).ToList();
        var columns = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => tableIds.Contains(c.TableDefId) && !c.IsDeleted)
            .OrderBy(c => c.Ordinal)
            .ThenBy(c => c.Id)
            .Select(c => new
            {
                c.TableDefId,
                c.Id,
                c.Code,
                c.DataType,
                c.IsMonthColumn,
                c.MonthNumber,
                c.UnitId,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var aliases = await db.MonthInputAliases
            .AsNoTracking()
            .Where(a => tableIds.Contains(a.TableDefId))
            .Select(a => new { a.TableDefId, a.Alias, a.MonthNumber, a.ColumnDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. live.Select(l => new LiveTable(
                l.TemplateId,
                l.TemplateCode,
                l.VersionId,
                l.TableDefId,
                l.TableCode,
                [.. columns.Where(c => c.TableDefId == l.TableDefId)
                    .Select(c => new LiveColumn(c.Id, c.Code, c.DataType, c.IsMonthColumn, c.MonthNumber, c.UnitId))],
                [.. aliases.Where(a => a.TableDefId == l.TableDefId).Select(a => a.Alias).Distinct(StringComparer.OrdinalIgnoreCase)])
            {
                MonthLinks = [.. aliases.Where(a => a.TableDefId == l.TableDefId).Select(a => new Domain.Services.MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId))],
                Layout = l.Layout,
                LayoutKind = l.LayoutKind,
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcStreamSource>> FindCalcSubjectsByCodeAsync(string code, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        var subjects = await db.CalcSubjects
            .AsNoTracking()
            .Where(s => s.Code == code)
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.Code, s.MethodologyId, IsStream = s.SourceEntityId != null, s.IsActive })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (subjects.Count == 0)
        {
            return [];
        }

        var ids = subjects.Select(s => s.Id).ToList();
        var rules = await db.CalcSubjectMethodologyRules
            .AsNoTracking()
            .Where(r => ids.Contains(r.CalcSubjectId))
            .OrderBy(r => r.Ordinal)
            .Select(r => new { r.CalcSubjectId, Rule = new CalcSubjectRuleInfo(r.Ordinal, r.Column, r.Op, r.Value, r.MethodologyId, null) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. subjects.Select(s => new CalcStreamSource(
                s.Id, s.Code, s.MethodologyId, s.IsStream,
                [.. rules.Where(r => r.CalcSubjectId == s.Id).Select(r => r.Rule)]) { IsActive = s.IsActive }),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetMethodologyDependenciesAsync(
        IReadOnlyCollection<int> fromMethodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fromMethodologyIds);
        if (fromMethodologyIds.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<int>>();
        }

        var ids = fromMethodologyIds.Distinct().ToList();
        var rows = await IdPortions.ReadAsync(
                ids,
                portion => db.MethodologyDependencies
                    .AsNoTracking()
                    .Where(d => portion.Contains(d.FromMethodologyId))
                    .OrderBy(d => d.Id)
                    .Select(d => new { d.FromMethodologyId, d.ToMethodologyId }),
                ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.FromMethodologyId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<int>)[.. g.Select(r => r.ToMethodologyId).Distinct().Order()]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> GetMethodologyIdsReadingTablesAsync(
        IReadOnlyCollection<string> tableCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableCodes);
        if (tableCodes.Count == 0)
        {
            return [];
        }

        var codes = tableCodes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return await (
                from r in db.MethodologyReadTables.AsNoTracking()
                join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                where codes.Contains(r.TableCode)
                      && (v.Status == TemplateVersionStatus.Published
                          || v.Status == TemplateVersionStatus.Deprecated)
                select v.MethodologyId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MethodologyOutput>> GetOutputsAsync(
        int methodologyVersionId, CancellationToken ct)
        => CachedAsync(
            methodologyVersionId,
            FormattableString.Invariant($"outputs|{methodologyVersionId}"), () => ReadOutputsAsync(methodologyVersionId, ct), ct);

    private async Task<IReadOnlyList<MethodologyOutput>> ReadOutputsAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyOutputs
            .AsNoTracking()
            .Where(o => o.MethodologyVersionId == methodologyVersionId)
            .OrderBy(o => o.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<string?> GetCategoryRuleAsync(int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyCategoryRules
            .AsNoTracking()
            .Where(r => r.MethodologyVersionId == methodologyVersionId)
            .Select(r => r.Expression)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetCategoryCodesAsync(int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyCategories
            .AsNoTracking()
            .Where(c => c.MethodologyVersionId == methodologyVersionId)
            .OrderBy(c => c.Ordinal)
            .ThenBy(c => c.Id)
            .Select(c => c.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyRequiredInput>> GetRequiredInputsAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyRequiredInputs
            .AsNoTracking()
            .Where(r => r.MethodologyVersionId == methodologyVersionId)
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyVersion>> GetPublishedVersionsOfAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return [];
        }

        var ids = methodologyIds.Distinct().Order().ToList();

        // PR5 AC-7: once per job (a whole-document press reads it for every month otherwise).
        return await CalculationJobCache.SharedReadAsync(
                "published-versions:" + string.Join(',', ids),
                async () => (IReadOnlyList<MethodologyVersion>)await IdPortions.ReadAsync(
                        ids,
                        portion => db.MethodologyVersions
                            .AsNoTracking()
                            .Where(v => portion.Contains(v.MethodologyId) && v.Status == TemplateVersionStatus.Published)
                            .OrderBy(v => v.MethodologyId)
                            .ThenByDescending(v => v.EffectiveFrom),
                        ct)
                    .ConfigureAwait(false),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyRule>> GetRulesOfVersionsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyVersionIds);
        if (methodologyVersionIds.Count == 0)
        {
            return [];
        }

        var ids = methodologyVersionIds.Distinct().Order().ToList();

        // Порядок у межах версії — той самий, що в GetRulesAsync: Priority, потім Id («перший збіг виграє», ФВ-13.4).
        return await IdPortions.ReadAsync(
                ids,
                portion => db.MethodologyRules
                    .AsNoTracking()
                    .Where(r => portion.Contains(r.MethodologyVersionId) && r.IsActive)
                    .OrderBy(r => r.MethodologyVersionId)
                    .ThenBy(r => r.Priority)
                    .ThenBy(r => r.Id),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyRequiredInput>> GetRequiredInputsOfVersionsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyVersionIds);
        if (methodologyVersionIds.Count == 0)
        {
            return [];
        }

        var ids = methodologyVersionIds.Distinct().Order().ToList();

        return await IdPortions.ReadAsync(
                ids,
                portion => db.MethodologyRequiredInputs
                    .AsNoTracking()
                    .Where(r => portion.Contains(r.MethodologyVersionId))
                    .OrderBy(r => r.MethodologyVersionId)
                    .ThenBy(r => r.Id),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> GetMethodologyIdsBoundToTableAsync(
        int tableDefId, CancellationToken ct)
        => await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && b.TableDefId == tableDefId)
            .Select(b => b.MethodologyId)
            .Distinct()
            .OrderBy(methodologyId => methodologyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetMethodologyIdsBoundPerTableAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        var ids = tableDefIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<int>>();
        }

        var rows = await db.CalculationBindings
                .AsNoTracking()
                .Where(b => b.IsActive && ids.Contains(b.TableDefId))
                .Select(b => new { b.TableDefId, b.MethodologyId })
                .Distinct()
                .OrderBy(b => b.TableDefId).ThenBy(b => b.MethodologyId)
                .ToListAsync(ct)
                .ConfigureAwait(false);

        var byTable = rows.ToLookup(r => r.TableDefId, r => r.MethodologyId);
        return ids.ToDictionary(id => id, id => (IReadOnlyList<int>)[.. byTable[id]]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyReadFieldInfo>> GetReadFieldsOfVersionsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyVersionIds);
        if (methodologyVersionIds.Count == 0)
        {
            return [];
        }

        var ids = methodologyVersionIds.Distinct().Order().ToList();
        return await IdPortions.ReadAsync(
                ids,
                portion => db.MethodologyReadFields
                    .AsNoTracking()
                    .Where(f => portion.Contains(f.MethodologyVersionId))
                    .OrderBy(f => f.MethodologyVersionId)
                    .ThenBy(f => f.FieldCode)
                    .Select(f => new MethodologyReadFieldInfo(f.MethodologyVersionId, f.FieldCode, f.OtherMonths, f.IsConditional, f.Guard)),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnBindingInfo>> GetColumnBindingsOfTableAsync(int tableDefId, CancellationToken ct)
    {
        var rows = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && b.TableDefId == tableDefId)
            .Join(db.Methodologies.AsNoTracking(), b => b.MethodologyId, m => m.Id,
                (b, m) => new { b.MethodologyId, Code = m.Code, m.NameL10n, b.ColumnDefId, b.OutputCode })
            .OrderBy(x => x.ColumnDefId)
            .ThenBy(x => x.MethodologyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new ColumnBindingInfo(r.MethodologyId, r.Code.ToString(), r.NameL10n, r.ColumnDefId, r.OutputCode))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> GetMethodologyIdsBoundToTablesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        if (tableDefIds.Count == 0)
        {
            return [];
        }

        var ids = tableDefIds.Distinct().ToList();

        return await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && ids.Contains(b.TableDefId))
            .Select(b => b.MethodologyId)
            .Distinct()
            .OrderBy(methodologyId => methodologyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Два запити на весь набір таблиць, не по запиту на таблицю: зріз —
    /// найгарячіше читання системи. Версії — УСІХ статусів: виведена з обігу
    /// версія лишається тією, що порахувала свої періоди.
    /// </remarks>
    public async Task<IReadOnlyList<ColumnResultBinding>> GetColumnResultBindingsAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        if (tableDefIds.Count == 0)
        {
            return [];
        }

        var ids = tableDefIds.ToList();

        var bindings = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.IsActive && ids.Contains(b.TableDefId))
            .OrderBy(b => b.Id)

            // ⛔ W15z: без стелі. Річна розкладка дає прив'язку на кожен місяць кожного виходу (LAND_UI 1.0.19.0 - 10 075,
            // 1.0.20.0 - 9 300), і стеля 10 000, обрізаючи за Id, мовчки ховала б результати найновіших прив'язок.
            // Обсяг обмежений самими таблицями запиту (прив'язки однієї версії шаблону).
            .Select(b => new { b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (bindings.Count == 0)
        {
            return [];
        }

        var byMethodology = await VersionsOfAsync([.. bindings.Select(b => b.MethodologyId).Distinct()], ct).ConfigureAwait(false);

        return bindings.ConvertAll(b => new ColumnResultBinding(
            b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson,
            [.. byMethodology[b.MethodologyId]]));
    }

    /// <inheritdoc />
    /// <remarks>
    /// As many commands as <see cref="GetColumnResultBindingsAsync"/>: bindings with approvals, then versions. An approved set this
    /// process has not read yet costs one more, once.
    /// </remarks>
    public Task<ResultBindings> GetResultBindingsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds, bool present, CancellationToken ct)
        => ResultBindingsAsync(documentId, periodKeys, tableDefIds, present, withVersions: true, ct);

    /// <inheritdoc />
    public Task<ResultBindings> GetResultBindingsWithoutVersionsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => ResultBindingsAsync(documentId, periodKeys, tableDefIds, present: true, withVersions: false, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnBindingInfo>> DescribeBindingsAsync(
        IReadOnlyCollection<ColumnResultBinding> bindings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (bindings.Count == 0)
        {
            return [];
        }

        var ids = bindings.Select(b => b.MethodologyId).Distinct().ToList();
        var named = (await db.Methodologies.AsNoTracking()
                .Where(m => ids.Contains(m.Id))
                .Select(m => new { m.Id, m.Code, m.NameL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(m => m.Id);

        return
        [
            .. bindings
                .Where(b => named.ContainsKey(b.MethodologyId))
                .OrderBy(b => b.ColumnDefId).ThenBy(b => b.MethodologyId)
                .Select(b => new ColumnBindingInfo(
                    b.MethodologyId, named[b.MethodologyId].Code.ToString(), named[b.MethodologyId].NameL10n, b.ColumnDefId, b.OutputCode)),
        ];
    }

    private async Task<ResultBindings> ResultBindingsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int> tableDefIds, bool present, bool withVersions,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        ArgumentNullException.ThrowIfNull(tableDefIds);
        if (tableDefIds.Count == 0)
        {
            return new ResultBindings([], []);
        }

        var (live, approved, ofYear) = await ApprovedBindingReads
            .ReadAsync(db, _approvedSets, documentId, periodKeys, tableDefIds, present, ct)
            .ConfigureAwait(false);
        List<int> methodologyIds =
            [.. live.Concat(approved.SelectMany(a => a.Items)).Concat(ofYear.SelectMany(y => y.Items)).Select(b => b.MethodologyId).Distinct()];
        if (methodologyIds.Count == 0)
        {
            return new ResultBindings([], [.. approved.Select(a => new ApprovedTableBindings(a.PeriodKey, a.SheetCopyId, a.TableDefId, []))]);
        }

        var versions = new Dictionary<int, IReadOnlyList<int>>();
        if (withVersions)
        {
            var byMethodology = await VersionsOfAsync(methodologyIds, ct).ConfigureAwait(false);
            versions = methodologyIds.ToDictionary(m => m, m => (IReadOnlyList<int>)[.. byMethodology[m]]);
        }

        ColumnResultBinding Full(ApprovedSetItem b)
            => new(b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson, versions.GetValueOrDefault(b.MethodologyId) ?? []);

        return new ResultBindings(
            [.. live.Select(Full)],
            [.. approved.Select(a => new ApprovedTableBindings(a.PeriodKey, a.SheetCopyId, a.TableDefId, [.. a.Items.Select(Full)]))],
            [.. ofYear.Select(y => new YearTableBindings(y.Year, y.TableDefId, y.ColumnDefIds, [.. y.Items.Select(Full)]))]);
    }

    /// <summary>All versions of the methodologies: a withdrawn one is still the one that calculated its months.</summary>
    private async Task<ILookup<int, int>> VersionsOfAsync(List<int> methodologyIds, CancellationToken ct)
        => (await IdPortions.ReadAsync(
                    methodologyIds,
                    portion => db.MethodologyVersions
                        .AsNoTracking()
                        .Where(v => portion.Contains(v.MethodologyId))
                        .OrderBy(v => v.Id)
                        .Select(v => new { v.Id, v.MethodologyId }),
                    ct)
                .ConfigureAwait(false))
            .ToLookup(v => v.MethodologyId, v => v.Id);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ «Актуальний прогін документа» — останній прогін зі статусом
    /// <c>Current</c>, у якому є числа ЦЬОГО документа (прогін належить
    /// проєкту й періоду, не документу). Входи — зміни <c>aud.CellChange</c>
    /// документа за період після ПОЧАТКУ прогону, крім <c>Recalculation</c>:
    /// формули шаблону пишуть свої комірки саме всередині прогону, і рахувати
    /// їх «зміною входів» означало б позначати застарілим кожен свіжий
    /// результат.
    ///
    /// ⛔ fx-stale-on-row-delete: a row insert, delete or restore (<c>aud.RowChange</c>, <c>TableDefId</c> of the row journal for
    /// the table filter) is an input change too - the same rule as <c>StaleInputChanges</c> of the list and the card; the
    /// submit gate (<c>SubmitBlockChecks</c>) reads this method.
    ///
    /// ⚠ Сирий SQL: <c>aud.*</c> немає в моделі EF (журнал пише
    /// <c>AuditWriter</c> через TVP).
    ///
    /// ⚠ Фільтр таблиць — через <c>cfg.ColumnDef.TableDefId</c> колонки зміни
    /// (<c>aud.CellChange.ColumnDefId</c> NOT NULL), перелік іде одним
    /// JSON-параметром (<c>OPENJSON</c>), як у <c>RuleCoverageReader</c>: число
    /// параметрів не залежить від кількості таблиць. Вибір прогону від фільтра
    /// НЕ залежить — прогін належить документу, не таблиці.
    /// </remarks>
    public async Task<CalculationFreshness> GetCalculationFreshnessAsync(
        long documentId, int periodKey, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        // ⚠ Прапорець окремим параметром, а не NULL у JSON: параметр без
        // значення не має типу, і план для двох форм запиту розійшовся б.
        var filterTables = tableDefIds is not null;
        var tablesJson = JsonSerializer.Serialize(tableDefIds ?? []);

        // ⛔ perf-stale-results-current-run: the run is checked by an APPLY with TOP (1), and the registries start from the versions of the
        // rows of that run. As EXISTS both could seek by the period only and read the whole month for every run of it.
        // Candidates are the runs that can have numbers of the document: its own and those of its whole project (as in the map,
        // StaleResultsByIdsQuery.CurrentRuns), not every current run of the month: with a run per document that was a seek per document.
        // ⛔ The seek by project and month and cr.DocumentId = d.Id hold the order "document, its candidates, their results". Without them
        // the plan started from all runs of the month and looked up the results, or the document, for each.
        // ✎ perf-doc-card: the same command counts the registries changed after the run, for the one run it has chosen. Results that are up
        // to date are the usual case, and they need no second command. A count, not EXISTS: EXISTS invites a plan that starts from the
        // registries and reads the rows of the run for each of them.
        var rows = await db.Database
            .SqlQuery<FreshnessRow>(FormattableStringFactory.Create($$"""
                SELECT m.RunId AS RunId, m.StartedAt AS StartedAt, m.InputsAsOf AS InputsAsOf, m.CalculatedAt AS CalculatedAt,
                       CASE WHEN m.RunId IS NOT NULL AND m.LastInputAt > m.StartedAt THEN m.LastInputAt END AS InputsChangedAt,
                       m.LastInputAt AS LastInputAt, m.SheetsJson AS SheetsJson, m.NumbersSinceJson AS NumbersSinceJson, m.RunOfDocument AS RunOfDocument, {{ApprovedSheets("{0}", "{1}")}} AS ApprovedSheets, {{PeriodSheetScope.SqlIncludedSheets("{0}", "{1}")}} AS IncludedSheets,
                       CASE WHEN {2} = CAST(1 AS bit) OR m.RunId IS NULL THEN 0 ELSE
                       (SELECT COUNT(*)
                          FROM (SELECT DISTINCT u.RegistryDefId AS RegistryDefId
                                  FROM (SELECT DISTINCT TOP (2147483647) cr.MethodologyVersionId AS MethodologyVersionId
                                          FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                         WHERE cr.PeriodKey = {1}
                                           AND cr.DocumentId = {0}
                                           AND cr.CalculationRunId = m.RunId) AS mv
                                  JOIN cfg.RegistryUse AS u ON u.SourceKind = 1 AND u.SourceId = mv.MethodologyVersionId) AS used
                          JOIN cfg.RegistryDef AS rd ON rd.Id = used.RegistryDefId
                         WHERE rd.DataChangedAt > m.InputsAsOf) END AS ChangedRegistries,
                       {{OfDocument(filterTables, StaleFormulaRegistries.Json("{0}", "{1}"))}} AS FormulaRegistriesJson,
                       {{OfDocument(filterTables, $"CASE WHEN m.RunId IS NULL THEN {StaleFormulaRegistries.RunlessJson("{0}", "{1}")} END")}} AS RunlessRegistriesJson,
                       {{OfDocument(filterTables, StaleFormulaRegistries.MarkedTables("{0}", "{1}", Application.Documents.CellChangeOrigins.FormulasNotWorkedOut))}} AS LostTables,
                       {{OfDocument(filterTables, StaleFormulaRegistries.MarkedTables("{0}", "{1}", Application.Documents.CellChangeOrigins.SheetNameChanged))}} AS RenamedTables,
                       {{OfDocument(filterTables, StaleFormulaRegistries.HeaderChangedAt("{0}", "{1}"), "datetime2")}} AS HeaderChangedAt,
                       {{OfDocument(filterTables, StaleFormulaRegistries.BeforeSheetRunJson("{0}", "{1}"))}} AS BeforeSheetRunJson,
                       {{MovedAfter(filterTables, "m", "{1}")}} AS MovedAfter
                  FROM {{(filterTables ? "(SELECT 1 AS One)" : StaleFormulaRegistries.ChangedReaders("{0}", "(SELECT CAST({1} AS int) AS PeriodKey)"))}} AS changed
                 OUTER APPLY (
                      SELECT TOP (1)
                             CASE WHEN has.One = 1 THEN cur.Id END AS RunId, cur.StartedAt AS StartedAt,
                             COALESCE(cur.InputsAsOfUtc, cur.StartedAt) AS InputsAsOf,
                             CASE WHEN has.One = 1 THEN cur.FinishedAt END AS CalculatedAt, sheets.Json AS SheetsJson,
                             sheets.NumbersSince AS NumbersSinceJson, sheets.OfDocument AS RunOfDocument, r.StartedAt AS Since,
                             (SELECT MAX(v.At) FROM (VALUES
                             {{LastInputChange("{1}", filterTables)}}
                             ) AS v (At)) AS LastInputAt
                        FROM doc.Document AS d
                        JOIN calc.CalculationRun AS cur WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey)))
                          ON cur.ProjectId = d.ProjectId
                         AND (cur.DocumentId IS NULL OR cur.DocumentId = d.Id)
                        OUTER APPLY (SELECT TOP (1) 1 AS One
                                       FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                      WHERE cr.PeriodKey = {1}
                                        AND cr.DocumentId = d.Id
                                        AND cr.CalculationRunId = cur.Id) AS has
                        {{RunOfSheets}}
                        WHERE d.Id = {0}
                          AND cur.Status = N'Current'
                          AND cur.PeriodKey = {1}
                          AND (cur.DocumentId = d.Id OR has.One = 1 OR d.CreatedAt <= cur.StartedAt)
                        ORDER BY has.One DESC, cur.Id DESC) AS m
                """, documentId, periodKey, filterTables, tablesJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows[0].MovedAfter is { } since)
        {
            var before = await new ColumnPathMapper(db).InputsBeforeMoveAsync(documentId, [(periodKey, since)], tableDefIds!, ct).ConfigureAwait(false);
            var at = before.Max(b => (DateTime?)b.At);
            rows[0] = rows[0] with { LastInputAt = at, InputsChangedAt = rows[0].RunId is not null && at > rows[0].StartedAt ? at : null };
        }

        // One line always: a document whose numbers come only from template formulas has no methodology run in it.
        var ofFormulas = FormulaRegistries(rows[0].FormulaRegistriesJson);
        if (rows[0].RunId is not { } runId)
        {
            // fx-registry-change-month-without-run: a month without a run, its formula cells calculated by edits, is judged by its rows.
            if (!filterTables && ofFormulas.Count == 0)
            {
                ofFormulas = FormulaRegistries(rows[0].RunlessRegistriesJson);
            }

            return OfRun(
                Freshness(null, null, [], ofFormulas),
                rows[0].StartedAt, rows[0].LastInputAt, rows[0].SheetsJson, rows[0].ApprovedSheets, rows[0].IncludedSheets, rows[0].LostTables, rows[0].RenamedTables, rows[0].HeaderChangedAt,
                rows[0].BeforeSheetRunJson, rows[0].NumbersSinceJson, rows[0].RunOfDocument);
        }

        // RT-25 (ФВ-9.19): правка ДОВІДНИКА, який читає методологія цього документа, теж робить
        // число застарілим. Лише для вікна «увесь документ» (панель результатів): фільтр таблиць —
        // це шлях подання аркуша, і блокувати подання правкою довідника в чужому аркуші — зміна
        // поведінки, якої ніхто не просив. Автоматичного перерахунку це НЕ запускає (R-14):
        // перерахунок ставить людина через `recalculate-impacted`.
        // ⚠ Ребра — `cfg.RegistryUse` версій методології (SourceKind = 1) для версій, що дали
        // результати ЦЬОГО документа в цьому прогоні. Kind 0 (template formulas) came with the first statement, and so did the
        // number of changed registries of the methodologies: none - nothing to read.
        var changed = filterTables || rows[0].ChangedRegistries == 0
            ? []
            : await db.Database
                .SqlQuery<RegistryChangeRow>($"""
                    SELECT rd.Code AS Code, rd.DataChangedAt AS ChangedAt
                      FROM (SELECT DISTINCT u.RegistryDefId AS RegistryDefId
                              FROM (SELECT DISTINCT TOP (2147483647) cr.MethodologyVersionId AS MethodologyVersionId
                                      FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                     WHERE cr.PeriodKey = {periodKey}
                                       AND cr.DocumentId = {documentId}
                                       AND cr.CalculationRunId = {runId}) AS mv
                              JOIN cfg.RegistryUse AS u ON u.SourceKind = 1 AND u.SourceId = mv.MethodologyVersionId) AS used
                      JOIN cfg.RegistryDef AS rd ON rd.Id = used.RegistryDefId
                     WHERE rd.DataChangedAt > {rows[0].InputsAsOf!.Value}
                     ORDER BY rd.Code
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

        // ⛔ L3-01: `SqlQuery` returns `datetime2` without a kind.
        changed = [.. changed.Select(c => c with { ChangedAt = DateTime.SpecifyKind(c.ChangedAt, DateTimeKind.Utc) })];
        return OfRun(
            Freshness(rows[0].CalculatedAt, rows[0].InputsChangedAt, changed, ofFormulas),
            rows[0].StartedAt, rows[0].LastInputAt, rows[0].SheetsJson, rows[0].ApprovedSheets, rows[0].IncludedSheets, rows[0].LostTables, rows[0].RenamedTables, rows[0].HeaderChangedAt,
            rows[0].BeforeSheetRunJson, rows[0].NumbersSinceJson, rows[0].RunOfDocument);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ P-1204-ISSUES-ONE-SOURCE: те саме правило, що <see cref="GetCalculationFreshnessAsync"/> (актуальний прогін документа
    /// за період, зміни входів після його старту, довідники — лише без фільтра таблиць), але для набору періодів: прогони й
    /// зміни входів — одним запитом (<c>OUTER APPLY</c> за періодами з <c>OPENJSON</c>), довідники — другим, на всі прогони.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, CalculationFreshness>> GetCalculationFreshnessManyAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var keys = periodKeys.Distinct().Order().ToList();
        var result = new Dictionary<int, CalculationFreshness>();
        if (keys.Count == 0)
        {
            return result;
        }

        var filterTables = tableDefIds is not null;
        var tablesJson = JsonSerializer.Serialize(tableDefIds ?? []);
        var periodsJson = JsonSerializer.Serialize(keys);

        var rows = await db.Database
            .SqlQuery<PeriodFreshnessRow>(FormattableStringFactory.Create($$"""
                SELECT p.PeriodKey AS PeriodKey,
                       x.RunId AS RunId, x.InputsAsOf AS InputsAsOf, x.CalculatedAt AS CalculatedAt,
                       CASE WHEN x.RunId IS NOT NULL AND x.LastInputAt > x.StartedAt THEN x.LastInputAt END AS InputsChangedAt,
                       x.StartedAt AS StartedAt, x.LastInputAt AS LastInputAt, x.SheetsJson AS SheetsJson, x.NumbersSinceJson AS NumbersSinceJson, x.RunOfDocument AS RunOfDocument, {{ApprovedSheets("{0}", "p.PeriodKey")}} AS ApprovedSheets, {{PeriodSheetScope.SqlIncludedSheets("{0}", "p.PeriodKey")}} AS IncludedSheets,
                       CASE WHEN {2} = CAST(1 AS bit) OR x.RunId IS NULL THEN 0 ELSE
                       (SELECT COUNT(*)
                          FROM (SELECT DISTINCT u.RegistryDefId AS RegistryDefId
                                  FROM (SELECT DISTINCT TOP (2147483647) cr.MethodologyVersionId AS MethodologyVersionId
                                          FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                         WHERE cr.PeriodKey = p.PeriodKey
                                           AND cr.DocumentId = {0}
                                           AND cr.CalculationRunId = x.RunId) AS mv
                                  JOIN cfg.RegistryUse AS u ON u.SourceKind = 1 AND u.SourceId = mv.MethodologyVersionId) AS used
                          JOIN cfg.RegistryDef AS rd ON rd.Id = used.RegistryDefId
                         WHERE rd.DataChangedAt > x.InputsAsOf) END AS ChangedRegistries,
                       {{OfDocument(filterTables, StaleFormulaRegistries.Json("{0}", "p.PeriodKey"))}} AS FormulaRegistriesJson,
                       {{OfDocument(filterTables, $"CASE WHEN x.RunId IS NULL THEN {StaleFormulaRegistries.RunlessJson("{0}", "p.PeriodKey")} END")}} AS RunlessRegistriesJson,
                       {{OfDocument(filterTables, StaleFormulaRegistries.MarkedTables("{0}", "p.PeriodKey", Application.Documents.CellChangeOrigins.FormulasNotWorkedOut))}} AS LostTables,
                       {{OfDocument(filterTables, StaleFormulaRegistries.MarkedTables("{0}", "p.PeriodKey", Application.Documents.CellChangeOrigins.SheetNameChanged))}} AS RenamedTables,
                       {{OfDocument(filterTables, StaleFormulaRegistries.HeaderChangedAt("{0}", "p.PeriodKey"), "datetime2")}} AS HeaderChangedAt,
                       {{OfDocument(filterTables, StaleFormulaRegistries.BeforeSheetRunJson("{0}", "p.PeriodKey"))}} AS BeforeSheetRunJson,
                       {{MovedAfter(filterTables, "x", "p.PeriodKey")}} AS MovedAfter
                  FROM {{(filterTables ? "(SELECT 1 AS One)" : StaleFormulaRegistries.ChangedReaders("{0}", "(SELECT CAST(q0.value AS int) AS PeriodKey FROM OPENJSON({1}) AS q0)"))}} AS changed
                 CROSS JOIN (SELECT CAST(j.value AS int) AS PeriodKey FROM OPENJSON({1}) AS j) AS p
                 OUTER APPLY (
                       SELECT TOP (1)
                              CASE WHEN has.One = 1 THEN cur.Id END AS RunId, cur.StartedAt AS StartedAt,
                              COALESCE(cur.InputsAsOfUtc, cur.StartedAt) AS InputsAsOf,
                              CASE WHEN has.One = 1 THEN cur.FinishedAt END AS CalculatedAt, sheets.Json AS SheetsJson,
                              sheets.NumbersSince AS NumbersSinceJson, sheets.OfDocument AS RunOfDocument, r.StartedAt AS Since,
                              (SELECT MAX(v.At) FROM (VALUES
                              {{LastInputChange("p.PeriodKey", filterTables)}}
                              ) AS v (At)) AS LastInputAt
                         FROM doc.Document AS d
                         JOIN calc.CalculationRun AS cur WITH (FORCESEEK(UX_CalculationRun_Current (ProjectId, PeriodKey)))
                           ON cur.ProjectId = d.ProjectId
                          AND (cur.DocumentId IS NULL OR cur.DocumentId = d.Id)
                         OUTER APPLY (SELECT TOP (1) 1 AS One
                                        FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                       WHERE cr.PeriodKey = p.PeriodKey
                                         AND cr.DocumentId = d.Id
                                         AND cr.CalculationRunId = cur.Id) AS has
                         {{RunOfSheets}}
                         WHERE d.Id = {0}
                           AND cur.Status = N'Current'
                           AND cur.PeriodKey = p.PeriodKey
                           AND (cur.DocumentId = d.Id OR has.One = 1 OR d.CreatedAt <= cur.StartedAt)
                         ORDER BY has.One DESC, cur.Id DESC) AS x
                """, documentId, periodsJson, filterTables, tablesJson))
            .OrderBy(r => r.PeriodKey)
            .Take(keys.Count)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var moved = rows.Where(r => r.MovedAfter is not null).Select(r => (r.PeriodKey, r.MovedAfter!.Value)).ToList();
        if (moved.Count > 0)
        {
            var before = (await new ColumnPathMapper(db).InputsBeforeMoveAsync(documentId, moved, tableDefIds!, ct).ConfigureAwait(false))
                .GroupBy(b => b.PeriodKey).ToDictionary(g => g.Key, g => g.Max(b => b.At));
            rows = [.. rows.Select(r => before.TryGetValue(r.PeriodKey, out var at)
                ? r with { LastInputAt = at, InputsChangedAt = r.RunId is not null && at > r.StartedAt ? at : null }
                : r)];
        }

        // RT-25: довідники — лише для вікна «увесь документ», як у одноперіодному читанні; одним запитом на всі прогони,
        // ✎ perf-doc-card: only for the runs after which a registry changed; the first command has counted them.
        var runs = rows.Where(r => r.RunId is not null && r.ChangedRegistries > 0).ToList();
        var registryByPeriod = new Dictionary<int, List<RegistryChangeRow>>();
        if (!filterTables && runs.Count > 0)
        {
            var runsJson = JsonSerializer.Serialize(runs.Select(r => new
            {
                run = r.RunId!.Value,
                period = r.PeriodKey,
                asOf = r.InputsAsOf!.Value.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture),
            }));
            var changes = await db.Database
                .SqlQuery<PeriodRegistryChangeRow>($"""
                    SELECT z.PeriodKey AS PeriodKey, z.Code AS Code, z.ChangedAt AS ChangedAt
                      FROM (SELECT rr.PeriodKey AS PeriodKey, rd.Code AS Code, rd.DataChangedAt AS ChangedAt
                              FROM OPENJSON({runsJson}) WITH (RunId bigint '$.run', PeriodKey int '$.period', AsOf datetime2 '$.asOf') AS rr
                             CROSS APPLY (SELECT DISTINCT u.RegistryDefId AS RegistryDefId
                                            FROM (SELECT DISTINCT TOP (2147483647) cr.MethodologyVersionId AS MethodologyVersionId
                                                    FROM calc.CalculationResult AS cr WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))
                                                   WHERE cr.PeriodKey = rr.PeriodKey
                                                     AND cr.DocumentId = {documentId}
                                                     AND cr.CalculationRunId = rr.RunId) AS mv
                                            JOIN cfg.RegistryUse AS u ON u.SourceKind = 1 AND u.SourceId = mv.MethodologyVersionId) AS used
                              JOIN cfg.RegistryDef AS rd ON rd.Id = used.RegistryDefId AND rd.DataChangedAt > rr.AsOf) AS z
                    """)
                .OrderBy(c => c.PeriodKey).ThenBy(c => c.Code)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var change in changes)
            {
                if (!registryByPeriod.TryGetValue(change.PeriodKey, out var list))
                {
                    registryByPeriod[change.PeriodKey] = list = [];
                }

                list.Add(new RegistryChangeRow(change.Code, DateTime.SpecifyKind(change.ChangedAt, DateTimeKind.Utc)));
            }
        }

        foreach (var row in rows)
        {
            // fx-registry-change-month-without-run: as for one month.
            var ofFormulas = FormulaRegistries(row.FormulaRegistriesJson);
            if (row.RunId is null && ofFormulas.Count == 0)
            {
                ofFormulas = FormulaRegistries(row.RunlessRegistriesJson);
            }

            var freshness = Freshness(
                row.CalculatedAt, row.InputsChangedAt, registryByPeriod.GetValueOrDefault(row.PeriodKey) ?? [], ofFormulas);
            result[row.PeriodKey] = OfRun(freshness, row.StartedAt, row.LastInputAt, row.SheetsJson, row.ApprovedSheets, row.IncludedSheets, row.LostTables, row.RenamedTables, row.HeaderChangedAt,
                row.BeforeSheetRunJson, row.NumbersSinceJson, row.RunOfDocument);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<bool> NoFormulaIsBehindAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var answer = await db.Database
            .SqlQuery<int>(FormattableStringFactory.Create(
                StaleFormulaRegistries.NothingBehind("{0}", "(SELECT CAST(q0.value AS int) AS PeriodKey FROM OPENJSON({1}) AS q0)"),
                documentId, JsonSerializer.Serialize(periodKeys.Distinct().Order())))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return answer is [1];
    }

    /// <summary>Registries read by template formulas and changed after the run (<see cref="StaleFormulaRegistries.Json"/>).</summary>
    private static List<FormulaRegistryRow> FormulaRegistries(string? json)
        => json is null ? [] : JsonSerializer.Deserialize<List<FormulaRegistryRow>>(json) ?? [];

    /// <param name="Code">Code of the registry; empty - the mark of a lost job, which names no registry.</param>
    /// <param name="ChangedAt">When it changed.</param>
    /// <param name="TableDefId">The table that has not been calculated since; <c>null</c> - the month has no run.</param>
    /// <param name="SheetCopyId">The copy of the sheet; <c>null</c> - the original.</param>
    /// <param name="SheetDefId">The sheet of the table.</param>
    /// <param name="IsKept">As <see cref="ChangedFormulaRegistry.IsKept"/>.</param>
    private sealed record FormulaRegistryRow(
        string Code, DateTime ChangedAt, int? TableDefId = null, long? SheetCopyId = null, int? SheetDefId = null, bool IsKept = false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, DateTime>> GetLastInputByTableAsync(
        long documentId, int periodKey, DateTime since, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);
        var tablesJson = JsonSerializer.Serialize(tableDefIds);
        var rows = await db.Database
            .SqlQuery<TableInputRow>($"""
                SELECT ISNULL(a.TableDefId, 0) AS TableDefId, MAX(x.At) AS At
                  FROM (SELECT y.TableDefId, MAX(y.At) AS At FROM (
                        SELECT cd.TableDefId, c.ChangedAt AS At
                          FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                          JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (PK_ColumnDef (Id))) ON cd.Id = c.ColumnDefId
                         WHERE c.DocumentId = {documentId} AND c.PeriodKey = {periodKey} AND c.ChangedAt > {since}
                           AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                        UNION ALL
                        SELECT rc.TableDefId, rc.ChangedAt
                          FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                         WHERE rc.DocumentId = {documentId} AND rc.PeriodKey = {periodKey} AND rc.ChangedAt > {since}
                           AND rc.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')) AS y
                         GROUP BY y.TableDefId) AS x
                  LEFT JOIN (SELECT DISTINCT CAST(j.value AS int) AS TableDefId FROM OPENJSON({tablesJson}) AS j) AS a ON a.TableDefId = x.TableDefId
                 WHERE a.TableDefId IS NOT NULL
                    OR EXISTS (SELECT 1
                                 FROM cfg.TableDef AS t
                                 JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                                WHERE t.Id = x.TableDefId
                                  AND s.TemplateVersionId NOT IN (SELECT s0.TemplateVersionId
                                                                    FROM OPENJSON({tablesJson}) AS j0
                                                                    JOIN cfg.TableDef AS t0 ON t0.Id = CAST(j0.value AS int)
                                                                    JOIN cfg.SheetDef AS s0 ON s0.Id = t0.SheetDefId))
                 GROUP BY ISNULL(a.TableDefId, 0)
                """)
            .OrderBy(r => r.TableDefId)
            .Take(tableDefIds.Count + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var last = rows.Where(r => r.TableDefId != 0).ToDictionary(r => r.TableDefId, r => DateTime.SpecifyKind(r.At, DateTimeKind.Utc));

        // Table 0: something was changed in a table of another version, before the month moved.
        if (last.Count < rows.Count)
        {
            foreach (var (_, table, at) in await new ColumnPathMapper(db)
                         .InputsBeforeMoveAsync(documentId, [(periodKey, since)], tableDefIds, ct).ConfigureAwait(false))
            {
                last[table] = last.TryGetValue(table, out var seen) && seen > at ? seen : at;
            }
        }

        return last;
    }

    private sealed record TableInputRow(int TableDefId, DateTime At);

    /// <summary>
    /// A column of the freshness statements that is told of the whole document only. ⛔ Asked for the tables of a sheet it is not in the statement at all:
    /// behind a condition on a parameter it was never read, but its plan was built and started each time, for a question that is asked for each sheet.
    /// </summary>
    /// <param name="filterTables">The statement is asked for some tables.</param>
    /// <param name="column">SQL of the column.</param>
    /// <param name="type">Its type.</param>
    private static string OfDocument(bool filterTables, string column, string type = "nvarchar(max)")
        => filterTables ? $"CAST(NULL AS {type})" : column;

    /// <summary>
    /// F175: since when to look for changes in tables of other versions, <c>NULL</c> - there are none. The journal keeps the ids of the version an entry was
    /// written on, so after a move the changes before it are not found by the tables of today, and a sheet would pass for up to date.
    /// </summary>
    /// <remarks>
    /// Asked only when nothing was found in the tables of today: what was written after the move is newer than what was written before it. ⛔ The move sets
    /// <c>ModifiedAt</c> of each table it moves; without such a table the journal is not looked through once more. That is why the conditions are steps of
    /// <c>CASE</c>: joined by <c>AND</c>, the server reads them in the order it likes.
    /// ⛔ The way goes from the entries of the document's month to their tables, step by step: each <c>APPLY</c> with <c>TOP</c> cuts nothing and is a barrier.
    /// As a plain join the server, told that few sheets exist, began from every table of the database and sought the journal for each of them again:
    /// a year of six sheets beside some 500 tables of others read 163,000 pages. A column and a table are looked up once, however many entries name them.
    /// </remarks>
    /// <param name="filterTables">Only the tables of parameter 3; the whole document needs no such question, every entry counts.</param>
    /// <param name="run">The run in the statement.</param>
    /// <param name="period">The month in the statement.</param>
    private static string MovedAfter(bool filterTables, string run, string period) => filterTables
        ? $$"""
            CASE WHEN {{run}}.LastInputAt IS NULL THEN
            CASE WHEN EXISTS (SELECT 1
                                FROM doc.TableInstance AS ti WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                               WHERE ti.PeriodKey = {{period}} AND ti.DocumentId = {0} AND ti.ModifiedAt > {{run}}.Since
                                 AND ti.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({3}) AS j)) THEN
            CASE WHEN EXISTS (SELECT 1
                                FROM (SELECT DISTINCT TOP (2147483647) o.TemplateVersionId AS TemplateVersionId
                                        FROM (SELECT DISTINCT TOP (2147483647) e.TableDefId AS TableDefId
                                                FROM (SELECT cd.TableDefId AS TableDefId
                                                        FROM (SELECT DISTINCT TOP (2147483647) c.ColumnDefId AS ColumnDefId
                                                                FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                                               WHERE c.DocumentId = {0} AND c.PeriodKey = {{period}} AND c.ChangedAt > {{run}}.Since
                                                                 AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')) AS cc
                                                       CROSS APPLY (SELECT TOP (1) d.TableDefId AS TableDefId
                                                                      FROM cfg.ColumnDef AS d WITH (FORCESEEK)
                                                                     WHERE d.Id = cc.ColumnDefId) AS cd
                                                      UNION ALL
                                                      SELECT rc.TableDefId AS TableDefId
                                                        FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                                                       WHERE rc.DocumentId = {0} AND rc.PeriodKey = {{period}} AND rc.ChangedAt > {{run}}.Since
                                                         AND rc.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')) AS e) AS w
                                       CROSS APPLY (SELECT TOP (1) t.SheetDefId AS SheetDefId FROM cfg.TableDef AS t WITH (FORCESEEK) WHERE t.Id = w.TableDefId) AS ws
                                       CROSS APPLY (SELECT TOP (1) s.TemplateVersionId AS TemplateVersionId
                                                      FROM cfg.SheetDef AS s WITH (FORCESEEK)
                                                     WHERE s.Id = ws.SheetDefId) AS o) AS v
                               WHERE v.TemplateVersionId NOT IN (SELECT s0.TemplateVersionId
                                                                   FROM OPENJSON({3}) AS j0
                                                                   JOIN cfg.TableDef AS t0 ON t0.Id = CAST(j0.value AS int)
                                                                   JOIN cfg.SheetDef AS s0 ON s0.Id = t0.SheetDefId))
                 THEN {{run}}.Since END END END
            """
        : "CAST(NULL AS datetime2)";

    /// <summary>
    /// The dates of the last cell and the last row changed after the run <c>r</c> began: two lines of a <c>VALUES</c>. Lines the
    /// recalculation itself wrote don't count.
    /// </summary>
    /// <remarks>
    /// perf-freshness-last-edit: the index of the journal holds all the whole document needs, so a page covers about a hundred edits. With
    /// one text for both readers every edit after the run was looked up in the table for its column (two pages each: 47 000 for 20 000
    /// edits), and the condition behind a flag never let the plan drop that.
    /// ⛔ The index is named: a plan made for a document edited a moment ago walks the journal back from its end and stops at once, but for
    /// any other document it walks all documents' edits since the run. For the tables of a sheet each entry is looked up for its column, and when the
    /// document has much of the journal the server took one read of the journal of everybody instead, kept for the question: 272,000 pages for a month with
    /// three edits beside 50,000 entries of others, 34 with the index. Statistics were fresh.
    /// ⛔ The key of the column is named for the same reason: told of some 500 edits the server copied the columns of all templates into a spool first, once
    /// for each sheet, to look up 36 of them there (10,900 pages of 11,800 beside 5,100 columns).
    /// The price that stays: about three pages for each entry after the run. 100,000 of them in a month cost 313,434 pages, with this index too.
    /// </remarks>
    /// <param name="period">The month in the statement.</param>
    /// <param name="filterTables">Only the tables of parameter 3.</param>
    private static string LastInputChange(string period, bool filterTables)
    {
        var cellTables = filterTables
            ? """
              AND EXISTS (SELECT 1
                            FROM cfg.ColumnDef AS cd WITH (FORCESEEK (PK_ColumnDef (Id)))
                           WHERE cd.Id = c.ColumnDefId
                             AND cd.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({3}) AS j))
              """
            : string.Empty;
        var rowTables = filterTables ? "AND rc.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({3}) AS j)" : string.Empty;
        return $$"""
            ((SELECT MAX(c.ChangedAt)
                FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
               WHERE c.DocumentId = {0}
                 AND c.PeriodKey = {{period}}
                 AND c.ChangedAt > r.StartedAt
                 AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                 {{cellTables}})),
            ((SELECT MAX(rc.ChangedAt)
                FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
               WHERE rc.DocumentId = {0}
                 AND rc.PeriodKey = {{period}}
                 AND rc.ChangedAt > r.StartedAt
                 AND rc.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
                 {{rowTables}}))
            """;
    }

    /// <summary>
    /// The answer for one month: a registry read by a methodology and by a formula is named once. ⛔ L3-01: the moments come from SQL
    /// without a kind; without <c>SpecifyKind</c> they would leave the API without «Z».
    /// </summary>
    private static CalculationFreshness Freshness(
        DateTime? calculatedAt, DateTime? inputsChangedAt, List<RegistryChangeRow> ofMethodologies, List<FormulaRegistryRow> ofFormulas)
        => new(
            Utc(calculatedAt),
            Utc(ofMethodologies.Select(c => (DateTime?)c.ChangedAt).Concat(ofFormulas.Select(c => (DateTime?)c.ChangedAt)).Append(inputsChangedAt).Max()),
            [.. ofMethodologies.Select(c => c.Code).Concat(ofFormulas.Select(c => c.Code)).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)])
        {
            FormulaRegistries = [.. ofFormulas.Where(c => c.Code.Length > 0).Select(c => new ChangedFormulaRegistry(c.Code, c.TableDefId, c.SheetCopyId, c.SheetDefId, c.IsKept))],
        };

    /// <summary>What the last run of the month says about single sheets (<see cref="CalculationFreshness.OfSheet"/>); without one it was never calculated.</summary>
    private static CalculationFreshness OfRun(CalculationFreshness freshness, DateTime? startedAt, DateTime? lastInputAt, string? sheetsJson, string? approvedSheets, string? includedSheets,
        string? lostTables, string? renamedTables, DateTime? headerChangedAt, string? beforeSheetRunJson, string? numbersSinceJson, bool? runOfDocument)
        => freshness with
        {
            NeverCalculated = startedAt is null,
            RunStartedAt = Utc(startedAt),
            LastInputAt = Utc(lastInputAt),
            Sheets = SheetMoments.ReadEntries(sheetsJson),
            NumbersSince = NumbersSince.ReadEntries(numbersSinceJson),
            RunOfDocument = runOfDocument,
            ApprovedSheets = Ids(approvedSheets) ?? [],
            IncludedSheets = Ids(includedSheets),
            LostFormulaTables = MarkedTables(lostTables),
            RenamedSheetTables = MarkedTables(renamedTables),
            HeaderChangedAt = Utc(headerChangedAt),
            RegistriesBeforeSheetRun = [.. FormulaRegistries(beforeSheetRunJson).Select(r => r.Code).Order(StringComparer.Ordinal)],
        };

    /// <summary>The marked tables and their moments (<see cref="StaleFormulaRegistries.MarkedTables"/>).</summary>
    private static Dictionary<int, DateTime> MarkedTables(string? json)
        => (json is null ? null : JsonSerializer.Deserialize<Dictionary<int, DateTime>>(json))?
            .ToDictionary(t => t.Key, t => DateTime.SpecifyKind(t.Value, DateTimeKind.Utc)) ?? [];

    private static int[]? Ids(string? listed)
        => listed is null ? null : [.. listed.Split(',').Select(id => int.Parse(id, System.Globalization.CultureInfo.InvariantCulture))];

    /// <summary>
    /// The moments of the sheets a partial run <c>cur</c> has recorded, and <c>r.StartedAt</c>: since when the changes of the inputs are
    /// looked for. It is the start of the run, or the oldest of those moments: the last change is then compared with the sheet asked for.
    /// The profile of a full run isn't read, it has none. An approved sheet is asked about by nobody, and its moment only gets older: it
    /// doesn't pull the start back. Approved is what the calculation leaves out: the original, in a version with approvals.
    /// </summary>
    private static readonly string RunOfSheets = $"""
        CROSS APPLY (SELECT CASE WHEN {FullCalculation.IsKnownFull("cur")} OR ISJSON(cur.ModulesProfileJson) = 0 THEN NULL
                                 ELSE JSON_QUERY(cur.ModulesProfileJson, '$.sheets') END AS Json,
                            CASE WHEN {FullCalculation.IsKnownFull("cur")} OR ISJSON(cur.ModulesProfileJson) = 0 THEN NULL
                                 ELSE JSON_QUERY(cur.ModulesProfileJson, '$.{NumbersSince.ProfileKey}') END AS NumbersSince,
                            CASE WHEN {FullCalculation.IsKnownFull("cur")} THEN NULL ELSE {FullCalculation.IsOfDocument("cur")} END AS OfDocument) AS sheets
        CROSS APPLY (SELECT {ApprovedSheets("d.Id", "cur.PeriodKey")} AS Ids) AS approved
        CROSS APPLY (SELECT COALESCE((SELECT MIN(TRY_CAST(e.value AS datetime2(3))) FROM OPENJSON(sheets.Json) AS e
                                            WHERE CONCAT(N',', approved.Ids, N',') NOT LIKE CONCAT(N'%,', e.[key], N',%')), cur.StartedAt) AS StartedAt) AS r
        """;

    /// <summary>The approved sheets of a document in a month; asked beside the run, since a month without one has approved sheets too.</summary>
    /// <remarks>By the document, in the one index that has all it needs: which one the server takes is not left to its guess.</remarks>
    private static string ApprovedSheets(string document, string period) => $"""
        STUFF((SELECT CONCAT(N',', a.SheetDefId)
                 FROM wf.ApprovalState AS a WITH (FORCESEEK (IX_ApprovalState_Document (DocumentId, PeriodKey)))
                 JOIN cfg.SheetDef AS sd ON sd.Id = a.SheetDefId
                 JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.WorkflowMode = 0
                WHERE a.DocumentId = {document} AND a.PeriodKey = {period} AND a.SheetCopyId IS NULL AND a.Status = 2
                  FOR XML PATH(N'')), 1, 1, N'')
        """;

    /// <summary>✎ P-1204-ISSUES-ONE-SOURCE: рядок пакетного читання свіжості (період; прогону може не бути).</summary>
    public sealed record PeriodFreshnessRow(
        int PeriodKey, long? RunId, DateTime? StartedAt, DateTime? InputsAsOf, DateTime? CalculatedAt, DateTime? InputsChangedAt,
        DateTime? LastInputAt, string? SheetsJson, string? ApprovedSheets, string? IncludedSheets, int ChangedRegistries, string? FormulaRegistriesJson, string? RunlessRegistriesJson,
        string? LostTables, string? RenamedTables, DateTime? HeaderChangedAt, string? BeforeSheetRunJson, string? NumbersSinceJson, bool? RunOfDocument, DateTime? MovedAfter);

    /// <summary>✎ P-1204-ISSUES-ONE-SOURCE: довідник, змінений після прогону періоду.</summary>
    public sealed record PeriodRegistryChangeRow(int PeriodKey, string Code, DateTime ChangedAt);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, MethodologyVersionLabel>> GetVersionLabelsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyVersionIds);
        if (methodologyVersionIds.Count == 0)
        {
            return new Dictionary<int, MethodologyVersionLabel>();
        }

        var labels = await IdPortions.ReadAsync(
                methodologyVersionIds.Distinct(),
                portion => from version in db.MethodologyVersions.AsNoTracking()
                           where portion.Contains(version.Id)
                           join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                           orderby version.Id
                           select new { version.Id, methodology.Code, version.Version, methodology.NameL10n },
                ct)
            .ConfigureAwait(false);

        return labels.ToDictionary(l => l.Id, l => new MethodologyVersionLabel(l.Id, l.Code, l.Version, l.NameL10n));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Журнал спільний для шаблонів і методологій (<c>EntityType</c>), і
    /// <c>EntityId</c> — версія, а не методологія: звужується через
    /// <c>calc.MethodologyVersion</c>. Ім'я — з <c>sec.User</c> (F-16: «By user»
    /// числом не читається).
    /// </remarks>
    public async Task<MethodologyPublicationsDto> ListPublicationsAsync(
        int methodologyId, CancellationToken ct)
    {
        // ⛔ L3-01: `SqlQuery<…>` віддає `datetime2` з `Kind = Unspecified`; `SpecifyKind` — до JSON, інакше без «Z».
        var entries = await db.Database
            .SqlQuery<MethodologyPublicationEntry>($"""
                SELECT TOP ({MaxPublications})
                       e.Id, e.ChangedAt, v.Id AS MethodologyVersionId, v.Version, e.ChangeReason,
                       e.ChangedByUserId, COALESCE(NULLIF(u.DisplayName, N''), u.UserName) AS ChangedByName,
                       e.ResultDiffJson
                  FROM aud.PublicationEvent AS e
                  JOIN calc.MethodologyVersion AS v ON v.Id = e.EntityId
                  LEFT JOIN sec.[User] AS u ON u.Id = e.ChangedByUserId
                 WHERE e.EntityType = N'calc.MethodologyVersion'
                   AND v.MethodologyId = {methodologyId}
                 ORDER BY e.ChangedAt DESC, e.Id DESC
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Counted only when the list is full: every entry carries the text of its differences, so they are not all read.
        var total = entries.Count < MaxPublications
            ? entries.Count
            : await db.Database
                .SqlQuery<int>($"""
                    SELECT COUNT(*) AS Value
                      FROM aud.PublicationEvent AS e
                      JOIN calc.MethodologyVersion AS v ON v.Id = e.EntityId
                     WHERE e.EntityType = N'calc.MethodologyVersion'
                       AND v.MethodologyId = {methodologyId}
                    """)
                .SingleAsync(ct)
                .ConfigureAwait(false);

        return new(
            [.. entries.Select(e => e with { ChangedAt = DateTime.SpecifyKind(e.ChangedAt, DateTimeKind.Utc) })],
            Ecr.Application.Common.ListPart.Of(entries.Count, total));
    }

    private static DateTime? Utc(DateTime? value)
        => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    /// <summary>Рядок запиту свіжості.</summary>
    /// <remarks>
    /// <c>InputsAsOf</c> — <c>COALESCE(InputsAsOfUtc, StartedAt)</c>: момент, відколи довідник вважається зміненим
    /// (N2-03; прогін із перенесеними результатами мірить від давнішого моменту, ніж власний старт). Правки комірок
    /// (<c>InputsChangedAt</c>) лишаються від <c>StartedAt</c>: власні аркуші прогін щойно перерахував.
    /// </remarks>
    public sealed record FreshnessRow(
        long? RunId, DateTime? StartedAt, DateTime? InputsAsOf, DateTime? CalculatedAt, DateTime? InputsChangedAt,
        DateTime? LastInputAt, string? SheetsJson, string? ApprovedSheets, string? IncludedSheets, int ChangedRegistries, string? FormulaRegistriesJson, string? RunlessRegistriesJson,
        string? LostTables, string? RenamedTables, DateTime? HeaderChangedAt, string? BeforeSheetRunJson, string? NumbersSinceJson, bool? RunOfDocument, DateTime? MovedAfter);

    /// <summary>Довідник, змінений після прогону (RT-25).</summary>
    public sealed record RegistryChangeRow(string Code, DateTime ChangedAt);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Сирий SQL, а не LINQ: потрібен і архів <c>arc.CalculationResult</c> — запит без фільтрів за статусом
    /// прогону, той самий предикат, що й у <c>MethodologyVersionDeletionStore</c>. ✎ <c>D-560</c>: рядків витіснених і
    /// невдалих прогонів у <c>calc.CalculationResult</c> після прибирання немає — гард бачить лише актуальні (і
    /// працюючі) прогони та архів.
    /// </remarks>
    public async Task<bool> AnyCalculationResultsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyVersionIds);

        foreach (var id in methodologyVersionIds.Distinct())
        {
            var used = await db.Database
                .SqlQuery<int>($"""
                    SELECT CASE WHEN EXISTS (SELECT 1 FROM calc.CalculationResult WHERE MethodologyVersionId = {id})
                                  OR EXISTS (SELECT 1 FROM arc.CalculationResult WHERE MethodologyVersionId = {id})
                                THEN 1 ELSE 0 END AS Value
                    """)
                .SingleAsync(ct)
                .ConfigureAwait(false);

            if (used == 1)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> GetTraceStepMethodologyIdsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return [];
        }

        var ids = methodologyIds.Distinct().Order().ToList();
        return await CalculationJobCache.SharedReadAsync(
                "trace-steps:" + string.Join(',', ids),
                async () => (IReadOnlyList<int>)await db.Methodologies
                    .AsNoTracking()
                    .Where(m => m.TraceSteps && ids.Contains(m.Id))
                    .Select(m => m.Id)
                    .ToListAsync(ct)
                    .ConfigureAwait(false),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Версії ЗАВАНТАЖУЮТЬСЯ разом із методологією і відстежуються: агрегат
    /// потрібен, щоб перевірити перетин вікон і опублікувати версію в одній
    /// транзакції. <c>AsNoTracking</c> тут зробив би публікацію
    /// беззмістовною — зміни нікуди не збереглися б.
    /// </remarks>
    public async Task<Methodology?> FindByVersionAsync(int methodologyVersionId, CancellationToken ct)
    {
        var methodologyId = await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => v.Id == methodologyVersionId)
            .Select(v => (int?)v.MethodologyId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (methodologyId is not { } id)
        {
            return null;
        }

        return await db.Methodologies
            .Include(m => m.Versions)
            .FirstOrDefaultAsync(m => m.Id == id, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Тести читаються з <c>calc.TestCase</c> (`P-08`). Порожній набір і
    /// далі означає «зеленого тесту немає», і публікація відхиляється
    /// (ФВ-9.12) — але тепер це стан **даних**, а не відсутність таблиці.
    /// <para>
    /// ⛔ Зіпсований JSON тесту не мовчить: він робить тест **червоним**, а не
    /// відсутнім. «Не змогли прочитати, отже все гаразд» — саме та підміна,
    /// через яку публікація без перевірки виглядає як публікація з перевіркою.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<MethodologyTestCase>> GetTestCasesAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        var rows = await db.MethodologyTestCases
            .AsNoTracking()
            .Where(t => t.MethodologyVersionId == methodologyVersionId)
            .OrderBy(t => t.Code)
            .Select(t => new { t.Code, t.InputJson, t.ExpectedJson, t.Tolerance })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new List<MethodologyTestCase>(rows.Count);

        foreach (var row in rows)
        {
            var input = Deserialize<CalculationInput>(row.InputJson, row.Code, "вхід");

            // Аудит ent3, P2: тести, записані до перевірки форми (`"{}"`), мають Arguments = null,
            // і симуляція падала 500 на прогоні. Без аргументів прогін дасть червоний вердикт, а не збій.
            if (input.Arguments is null)
            {
                input = input with { Arguments = [] };
            }
            var expected = Deserialize<Dictionary<string, decimal>>(row.ExpectedJson, row.Code, "очікуваний вихід");

            result.Add(new MethodologyTestCase(row.Code, input, expected, row.Tolerance));
        }

        return result;
    }

    /// <summary>Налаштування розбору тестів; спільні на всі виклики.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions TestCaseOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Розбирає JSON тесту або називає, що саме зіпсовано.</summary>
    private static T Deserialize<T>(string json, string code, string part)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<T>(json, TestCaseOptions)
                   ?? throw new InvalidOperationException($"Test '{code}': {part} is empty.");
        }
        catch (System.Text.Json.JsonException error)
        {
            throw new InvalidOperationException($"Test '{code}': {part} is unreadable.", error);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Версія бібліотеки — з <see cref="ResolveImportsAsync"/>, а не власним запитом:
    /// правило вибору задане один раз (<c>H-24d-4</c>), і третя його копія тут дала б
    /// прогону іншу редакцію <c>Common</c>, ніж публікації.
    ///
    /// ⚠ Склад читається без відстеження: це чужа версія, прогін і публікація її лише
    /// читають. Відстежені формули бібліотеки потрапили б у <c>SaveChanges</c> публікації
    /// викликача — разом з усім, що там могло випадково змінитися.
    ///
    /// ⚠ Константи — через <see cref="GetConstantsAsync"/>: стеля там відмовляє, а не
    /// обрізає, і для бібліотеки це так само важливо, як для своєї версії.
    /// </remarks>
    public async Task<IReadOnlyList<MethodologyLibraryContent>> GetLibraryContentsAsync(
        int methodologyVersionId, DateOnly onDate, CancellationToken ct)
    {
        var libraries = await ResolveImportsAsync(methodologyVersionId, onDate, ct).ConfigureAwait(false);
        var contents = new List<MethodologyLibraryContent>(libraries.Count);

        foreach (var library in libraries)
        {
            if (library.MethodologyVersionId is not { } versionId)
            {
                contents.Add(new MethodologyLibraryContent(library, null, null, [], []));
                continue;
            }

            var modes = await db.MethodologyVersions
                .AsNoTracking()
                .Where(v => v.Id == versionId)
                .Select(v => new { v.NumericMode, v.CalendarMode })
                .FirstAsync(ct)
                .ConfigureAwait(false);

            var formulas = await db.MethodologyFormulas
                .AsNoTracking()
                .Where(f => f.MethodologyVersionId == versionId)
                .OrderBy(f => f.EvaluationOrder)
                .ThenBy(f => f.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var constants = await GetConstantsAsync(versionId, ct).ConfigureAwait(false);

            contents.Add(new MethodologyLibraryContent(
                library, modes.NumericMode, modes.CalendarMode, formulas, constants));
        }

        return contents;
    }
}

/// <summary>Реалізація <see cref="IConstantStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// Порт віддає **кандидатів**, а не готове значення: звуження за категорією і
/// речовиною та вибір темпорального інтервалу — правила предметної області
/// (ФВ-16.5), і живуть вони в <c>ConstantResolver</c>. Зокрема правило «кілька
/// кандидатів на одну дату — помилка конфігурації» неможливо перевірити, якщо
/// сховище вже вибрало один запис.
/// </remarks>
public sealed class ConstantStore(EcrDbContext db) : IConstantStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyConstant>> GetCandidatesAsync(
        int methodologyVersionId, string code, CancellationToken ct)
        => await db.MethodologyConstants
            .AsNoTracking()
            .Where(c => c.MethodologyVersionId == methodologyVersionId && c.Code == code)
            .OrderBy(c => c.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
