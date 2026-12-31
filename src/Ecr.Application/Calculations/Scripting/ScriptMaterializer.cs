// src/Ecr.Application/Calculations/Scripting/ScriptMaterializer.cs
using System.Globalization;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>Що саме матеріалізувати понад виходи, речовини, імпорти й таблиці читання.</summary>
/// <param name="Publish">
/// Публікація: додати відсутні прив'язки виходів до колонок, записати залежності від методологій-джерел
/// (<c>calc.MethodologyDependency</c>) і ребра довідників (<c>cfg.RegistryUse</c>). Збереження чернетки — <c>false</c>.
/// </param>
public sealed record ScriptMaterializeOptions(bool Publish);

/// <summary>Підсумок матеріалізації.</summary>
/// <param name="AddedBindings">Скільки прив'язок виходів до колонок додано (лише при публікації).</param>
/// <param name="BoundOutputCodes">Виходи, що мають хоч одну активну прив'язку (після додавання).</param>
/// <param name="DependencyMethodologyIds">Методології, від яких залежить версія (імпорти й джерела результатів).</param>
/// <param name="Added">The added bindings themselves, tracked: the publication may still switch one of them off.</param>
/// <param name="RowTables">Codes of the tables the script calculates.</param>
/// <param name="LiveTableIds">The live tables with these codes, read before the check of the script.</param>
public sealed record ScriptMaterialization(
    int AddedBindings,
    IReadOnlyList<string> BoundOutputCodes,
    IReadOnlyList<int> DependencyMethodologyIds,
    IReadOnlyList<CalculationBinding>? Added = null,
    IReadOnlyList<string>? RowTables = null,
    IReadOnlyList<int>? LiveTableIds = null)
{
    /// <summary>Columns that this publication leaves without the result because of their unit; the version before did not fill them either.</summary>
    public IReadOnlyList<ColumnLeftForUnit> LeftForUnit { get; init; } = [];

    /// <summary>Columns kept once for the year: they have the name of a result, and a result belongs to a month.</summary>
    public IReadOnlyList<ColumnLeftForYear> LeftForYear { get; init; } = [];

    /// <summary>
    /// Asks again about retired registry fields and keeps the rows of the registries locked until the commit; call right before
    /// the version is published.
    /// </summary>
    public Func<CancellationToken, Task>? HoldRetiredFields { get; init; }
}

/// <summary>
/// Матеріалізація скрипта в «дитячі» таблиці версії (MS, план 5.1, 13.1, 13.9): виходи, речовини, імпорти, таблиці
/// читання; при публікації — ще й прив'язки виходів до колонок (лише додавання), залежності й ребра довідників.
/// </summary>
/// <remarks>
/// ⚠ Усі зміни — у трекері змін: зберігає викликач (<see cref="IUnitOfWork"/>) тією ж транзакцією, що й текст.
/// Передумова: скрипт скомпільовано й перевірено без діагностик (<see cref="ScriptEnvironmentChecker"/>).
/// </remarks>
public sealed class ScriptMaterializer(
    IMethodologyStore methodologies,
    IMethodologyDraftStore drafts,
    IUnitCatalog units,
    ICalculationBindingStore bindings,
    IRegistryStore? registries = null,
    IRegistryUseStore? registryUses = null,
    MonthColumnCodes? monthCodes = null)
{
    private readonly MonthColumnCodes _monthCodes = monthCodes ?? MonthColumnCodes.Default;

    /// <summary>Ім'я «формули» в ребрах <c>cfg.RegistryUse</c>: скрипт — одна одиниця читання довідників.</summary>
    public const string RegistryUseSource = "script";

    /// <summary>Матеріалізує скрипт версії.</summary>
    /// <param name="versionId">Версія методології.</param>
    /// <param name="methodologyId">Методологія-власник.</param>
    /// <param name="script">Скомпільований скрипт.</param>
    /// <param name="environment">Результат перевірки оточення (живі таблиці, джерела результатів).</param>
    /// <param name="options">Обсяг матеріалізації.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Підсумок.</returns>
    public async Task<ScriptMaterialization> MaterializeAsync(
        int versionId,
        int methodologyId,
        CompiledScript script,
        ScriptEnvironment environment,
        ScriptMaterializeOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(options);

        var catalog = await units.GetAsync(ct).ConfigureAwait(false);

        var outputs = script.Outputs
            .Select(o => new ScriptOutputRow(
                o.Code,
                catalog.Units.TryGetValue(o.UnitCode, out var unit)
                    ? unit.Id
                    : throw new InvalidOperationException($"Одиниці «{o.UnitCode}» немає: скрипт має бути перевірений до матеріалізації."),
                o.Ordinal,
                o.IsPerSubstance))
            .ToList();
        await methodologies.ReplaceScriptOutputsAsync(versionId, outputs, ct).ConfigureAwait(false);

        var found = script.Substances.Count == 0
            ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            : await ResolveSubstancesAsync(versionId, methodologyId, script.Substances, ct).ConfigureAwait(false);
        await methodologies
            .ReplaceScriptSubstancesAsync(
                versionId, [.. script.Substances.Where(found.ContainsKey).Select(c => found[c])], ct)
            .ConfigureAwait(false);

        var importIds = new List<int>();
        foreach (var code in script.Imports)
        {
            if (await drafts.FindByCodeAsync(code, ct).ConfigureAwait(false) is { } library)
            {
                importIds.Add(library.Id);
            }
        }

        await methodologies.ReplaceScriptImportsAsync(versionId, importIds, ct).ConfigureAwait(false);
        await methodologies.ReplaceScriptReadTablesAsync(versionId, script.ReadTables, ct).ConfigureAwait(false);

        var dependencies = importIds
            .Concat(environment.ResultSourceMethodologyIds)
            .Where(id => id != methodologyId)
            .Distinct()
            .Order()
            .ToList();

        if (!options.Publish)
        {
            return new ScriptMaterialization(0, [], dependencies);
        }

        var (added, bound, left, ofYear) = await BindOutputsAsync(methodologyId, script, environment, catalog, ct).ConfigureAwait(false);
        await methodologies.ReplaceDependenciesAsync(methodologyId, dependencies, ct).ConfigureAwait(false);

        // ✎ D-568: поля власної таблиці, які читає скрипт (прохід читача — RecalculationJob.ReaderPeriodsOfOwnersAsync).
        await methodologies.ReplaceScriptReadFieldsAsync(versionId, await ReadFieldsAsync(script, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        await ReplaceRegistryUsesAsync(versionId, methodologyId, script, environment.RowTables, hold: false, ct)
            .ConfigureAwait(false);
        await ReplaceDerivedRulesAsync(versionId, script, environment.RowTables, ct).ConfigureAwait(false);

        return new ScriptMaterialization(added.Count, bound, dependencies, added)
        {
            LeftForUnit = left,
            LeftForYear = ofYear,
            HoldRetiredFields = registries is null
                ? null
                : token => RefuseRetiredFieldReadsAsync(versionId, methodologyId, script, environment.RowTables, hold: true, token),
        };
    }

    /// <summary>
    /// Код речовини скрипта → запис довідника: спершу речовини, які версія ВЖЕ має (клон джерела чи попереднє збереження), лише
    /// решта — кандидатами <see cref="IMethodologyStore.FindSubstanceCandidatesAsync"/> через <see cref="ScriptSubstanceResolver"/>.
    /// </summary>
    /// <remarks>
    /// ⛔ c11-10: той самий код буває в кількох довідниках речовин (LAND_HSE400_SUBSTANCE «C333» і LAND_AIR_SUBSTANCE «E333» мають
    /// SUBSTANCE_CODE 333), а колишній пошук брав запис із меншим Id. Збереження тексту клону мігрованої версії пересаджувало її
    /// речовини на чужий довідник: виходи писались би з іншими SubstanceEntryId, золотий набір (очікування за E333…) червонів
    /// «виходу не було», а звіти за речовиною лишались би порожніми. Неоднозначний код тут не береться: його вже назвала
    /// перевірка оточення (<c>ambiguousSubstance</c>), і матеріалізація з діагностиками не йде.
    /// </remarks>
    private async Task<Dictionary<string, long>> ResolveSubstancesAsync(
        int versionId, int methodologyId, IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        var current = await methodologies.GetSubstanceCodesAsync(versionId, ct).ConfigureAwait(false);
        var candidates = await methodologies.FindSubstanceCandidatesAsync(codes, methodologyId, ct).ConfigureAwait(false);
        return new Dictionary<string, long>(
            ScriptSubstanceResolver.Resolve(codes, current, candidates).Found, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Порівнює те, що дала б матеріалізація скрипта (виходи, речовини, імпорти), з ТИМ, що вже лежить у версії
    /// (<c>calc.MethodologyOutput</c>, <c>calc.MethodologySubstance</c>, <c>calc.MethodologyImport</c>). Нічого не пише.
    /// </summary>
    /// <remarks>
    /// Перемикання опублікованої версії на скрипт (MS, план 8.5) не має права змінити склад версії: інакше змінилися б
    /// колонки, які вона пише, чи речовини, за якими рахує. Виходи порівнюються за (код без регістру, одиниця,
    /// «по речовинах»); речовини й імпорти — за кодами без регістру.
    /// </remarks>
    /// <param name="versionId">Версія.</param>
    /// <param name="script">Скомпільований скрипт версії.</param>
    /// <param name="importsOnDate">Дата, на яку читаються оголошені імпорти (на склад не впливає).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="moduleLevel">
    /// Версія рівня <c>Module</c>: скрипт може мати виходів більше, ніж збережено (див. коментар у тілі); зайвими вважаються
    /// лише збережені виходи, яких скрипт не дає.
    /// </param>
    /// <returns>Проблеми: порожньо — склад збігається.</returns>
    public async Task<IReadOnlyList<PublishProblem>> DiffAgainstStoredAsync(
        int versionId, CompiledScript script, DateOnly importsOnDate, CancellationToken ct, bool moduleLevel = false)
    {
        ArgumentNullException.ThrowIfNull(script);

        var problems = new List<PublishProblem>();
        var catalog = await units.GetAsync(ct).ConfigureAwait(false);

        var actualSubstances = (await methodologies.GetSubstanceCodesAsync(versionId, ct).ConfigureAwait(false)).Values.ToList();

        // Версія без речовин: ознака «по речовинах» нічого не означає (виходу немає за чим множитися), а сховище
        // версій, створених через API/збирач, часто тримає її true за замовчуванням, тоді як скрипт без `foreach
        // substance` її не має. Без цього кожне таке перемикання відмовляло б через різницю, що не змінює жодного числа.
        var perSubstanceMatters = script.Substances.Count > 0 || actualSubstances.Count > 0;
        var expectedOutputs = script.Outputs
            .Select(o => OutputKey(o.Code, catalog.Units.TryGetValue(o.UnitCode, out var unit) ? unit.Id : -1, perSubstanceMatters && o.IsPerSubstance))
            .ToList();
        var actualOutputs = (await methodologies.GetOutputsAsync(versionId, ct).ConfigureAwait(false))
            .Select(o => OutputKey(o.Code, o.UnitId, perSubstanceMatters && o.IsPerSubstance))
            .ToList();
        // Рівень Module: скрипт оголошує вихід для КОЖНОЇ формули (по рядках F_… їх розкладає модуль), а збережена версія
        // тримає лише виходи, прив'язані до якорів таблиць, і виходи золотих тестів. Тож скрипт може мати більше виходів,
        // ніж збережено; а збережений вихід, якого скрипт не дає (чи з іншою одиницею), - справжня розбіжність.
        AddDifference(problems, "switch.problem.outputsDiffer", "outputs", versionId, expectedOutputs, actualOutputs, ignoreOnlyInScript: moduleLevel);

        AddDifference(problems, "switch.problem.substancesDiffer", "substances", versionId, script.Substances, actualSubstances);

        var actualImports = (await methodologies.ResolveImportsAsync(versionId, importsOnDate, ct).ConfigureAwait(false))
            .Select(i => i.MethodologyCode)
            .ToList();
        AddDifference(problems, "switch.problem.importsDiffer", "imports", versionId, script.Imports, actualImports);

        return problems;
    }

    /// <summary>
    /// Записує те, що перемикання на скрипт додає до версії: таблиці читання, залежності від методологій-джерел і
    /// ребра довідників. Виходи, речовини й імпорти вже збігаються (<see cref="DiffAgainstStoredAsync"/>) і не
    /// переписуються; прив'язки виходів не змінюються.
    /// </summary>
    /// <param name="versionId">Версія.</param>
    /// <param name="methodologyId">Методологія-власник.</param>
    /// <param name="script">Скомпільований скрипт.</param>
    /// <param name="environment">Результат перевірки оточення.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task WriteForSwitchAsync(
        int versionId, int methodologyId, CompiledScript script, ScriptEnvironment environment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(environment);

        await methodologies.ReplaceScriptReadTablesAsync(versionId, script.ReadTables, ct).ConfigureAwait(false);

        var importIds = new List<int>();
        foreach (var code in script.Imports)
        {
            if (await drafts.FindByCodeAsync(code, ct).ConfigureAwait(false) is { } library)
            {
                importIds.Add(library.Id);
            }
        }

        var dependencies = importIds
            .Concat(environment.ResultSourceMethodologyIds)
            .Where(id => id != methodologyId)
            .Distinct()
            .Order()
            .ToList();
        await methodologies.ReplaceDependenciesAsync(methodologyId, dependencies, ct).ConfigureAwait(false);
        await ReplaceRegistryUsesAsync(versionId, methodologyId, script, environment.RowTables, hold: true, ct)
            .ConfigureAwait(false);

        // ✎ D-568: поля власної таблиці, які читає скрипт.
        await methodologies.ReplaceScriptReadFieldsAsync(versionId, await ReadFieldsAsync(script, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        await ReplaceDerivedRulesAsync(versionId, script, environment.RowTables, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ integ-ms-script-rules: поля читання з умовами гілок (<see cref="ScriptBranchGuards"/>) — записи <c>entry()</c> розв'язуються
    /// тут, раз на збереження версії, щоб умову рядка обчислювали без звернень до бази.
    /// </summary>
    private async Task<IReadOnlyList<ScriptReadField>> ReadFieldsAsync(CompiledScript script, CancellationToken ct)
    {
        var entries = new Dictionary<(string, string), long?>();
        foreach (var entry in script.RegistryEntries)
        {
            var key = (entry.RegistryCode.ToUpperInvariant(), entry.EntryCode.ToUpperInvariant());
            if (!entries.ContainsKey(key))
            {
                entries[key] = await EntryIdAsync(entry.RegistryCode, entry.EntryCode, ct).ConfigureAwait(false);
            }
        }

        return ScriptReadFields.Of(
            script,
            ScriptBranchGuards.Of(script, (registry, code) => entries.GetValueOrDefault((registry.ToUpperInvariant(), code.ToUpperInvariant()))));
    }

    /// <summary>
    /// ✎ integ-ms-script-rules: правила рядків, виведені з умов <c>where</c> (<see cref="ScriptDerivedRules"/>). Версія з
    /// правилами людини (мігрована) їх не отримує — сховище лишає її правила.
    /// </summary>
    /// <param name="versionId">Версія-скрипт.</param>
    /// <param name="script">Скомпільований скрипт.</param>
    /// <param name="rowTables">Розв'язані таблиці речень <c>rows from</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки виведених правил записано (0 — умову не розпізнано або версія має правила людини).</returns>
    public async Task<int> ReplaceDerivedRulesAsync(
        int versionId, CompiledScript script, IReadOnlyList<LiveTable> rowTables, CancellationToken ct)
    {
        var derived = await ScriptDerivedRules
            .BuildAsync(versionId, script, rowTables, EntryIdAsync, ct)
            .ConfigureAwait(false);
        return await methodologies.ReplaceDerivedRulesAsync(versionId, derived.Rules, derived.Unrecognized, ct).ConfigureAwait(false)
            ? derived.Rules.Count
            : 0;
    }

    private async Task<long?> EntryIdAsync(string registryCode, string entryCode, CancellationToken ct)
    {
        if (registries is null
            || await registries.FindDefinitionAsync(registryCode, ct).ConfigureAwait(false) is not { } definition)
        {
            return null;
        }

        return (await registries.FindEntryByCodeAsync(definition.Id, entryCode, ct).ConfigureAwait(false))?.Id;
    }

    private static string OutputKey(string code, int unitId, bool perSubstance)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{code.ToUpperInvariant()}[unit {unitId}{(perSubstance ? ", per substance" : string.Empty)}]");

    private static void AddDifference(
        List<PublishProblem> problems,
        string messageKey,
        string what,
        int versionId,
        IReadOnlyCollection<string> expected,
        IReadOnlyCollection<string> actual,
        bool ignoreOnlyInScript = false)
    {
        var expectedSet = new HashSet<string>(expected, StringComparer.OrdinalIgnoreCase);
        var actualSet = new HashSet<string>(actual, StringComparer.OrdinalIgnoreCase);
        var fromScript = ignoreOnlyInScript
            ? []
            : expectedSet.Where(x => !actualSet.Contains(x)).Order(StringComparer.Ordinal).ToList();
        var stored = actualSet.Where(x => !expectedSet.Contains(x)).Order(StringComparer.Ordinal).ToList();
        if (fromScript.Count == 0 && stored.Count == 0)
        {
            return;
        }

        problems.Add(Calculations.PublishProblem.Of(
            messageKey,
            $"Version {versionId.ToString(CultureInfo.InvariantCulture)}: the {what} derived from the script differ from the stored ones "
            + $"(only in the script: {Join(fromScript)}; only stored: {Join(stored)}).",
            ("version", versionId.ToString(CultureInfo.InvariantCulture)),
            ("onlyInScript", Join(fromScript)),
            ("onlyStored", Join(stored))));
    }

    private static string Join(List<string> items) => items.Count == 0 ? "-" : string.Join(", ", items);

    /// <summary>
    /// Додає відсутні активні прив'язки <c>(колонка, методологія, вихід)</c> для колонок <c>Calculated</c> живих
    /// таблиць: код колонки дорівнює коду виходу або (місячна колонка) <c>&lt;вихід&gt;_M&lt;mm&gt;</c>.
    /// Наявні прив'язки не змінюються й не видаляються.
    /// </summary>
    /// <remarks>
    /// A pair whose units do not fit is refused only when it is new: the tables here belong to published template versions, which nobody can change. When
    /// the version published before gave the same result to the same table, the column stays as it is and the publication names it.
    /// </remarks>
    private async Task<(IReadOnlyList<CalculationBinding> Added, IReadOnlyList<string> Bound, IReadOnlyList<ColumnLeftForUnit> Left,
        IReadOnlyList<ColumnLeftForYear> OfYear)> BindOutputsAsync(
        int methodologyId, CompiledScript script, ScriptEnvironment environment, UnitCatalogSnapshot catalog, CancellationToken ct)
    {
        var existing = await bindings.ListAsync(methodologyId, ct).ConfigureAwait(false);
        var bound = new HashSet<string>(
            existing.Where(b => b.IsActive).Select(b => b.OutputCode), StringComparer.OrdinalIgnoreCase);
        var produced = script.Outputs.Select(o => o.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<CalculationBinding>();

        // fx-publish-duplicate-binding: output added by this publish, by column.
        var addedTo = new Dictionary<int, string>();
        var left = new List<ColumnLeftForUnit>();
        var ofYear = new List<ColumnLeftForYear>();
        EarlierPublication? earlier = null;

        // True - the pair is from before and is left alone; false - it is new. The commands run only when units do not fit.
        async Task<bool> LeaveAsync(LiveTable table, BoundTable? place, OutputInfo output, int? outputUnitId, LiveColumn column)
        {
            earlier ??= await ReadEarlierAsync(methodologyId, ct).ConfigureAwait(false);
            if (!earlier.Gave(output.Code, outputUnitId, table))
            {
                return false;
            }

            left.Add(new ColumnLeftForUnit(
                output.Code, output.UnitCode, table.TableCode, column.Code, OutputColumnUnits.CodeOf(column.UnitId, catalog),
                place?.Version.Version ?? table.TemplateCode));
            return true;
        }

        foreach (var table in environment.RowTables)
        {
            var monthNames = table.MonthNames(_monthCodes);
            foreach (var output in script.Outputs)
            {
                var outputUnitId = catalog.Units.TryGetValue(output.UnitCode, out var unit) ? unit.Id : (int?)null;

                // ms-bindings-summary: the same rule tells the methodology page which bindings are automatic.
                foreach (var column in ScriptOutputColumns.Of(table, output.Code, monthNames))
                {
                    if (existing.Any(b => b.ColumnDefId == column.Id
                                          && b.MethodologyId == methodologyId
                                          && string.Equals(b.OutputCode, output.Code, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    // E17: only new pairs; one from before stays, and the consistency check names it.
                    if (table.KeepsOnceForYear(column))
                    {
                        var place = await PlaceAsync(table, ct).ConfigureAwait(false);
                        ofYear.Add(new ColumnLeftForYear(output.Code, table.TableCode, column.Code, place?.Version.Version ?? table.TemplateCode));
                        continue;
                    }

                    // Two outputs of one methodology into one cell: the larger binding id won silently. A publish does not
                    // ADD such a pair; pairs that exist already stay as they are (nothing is added for them).
                    // A binding of an output this script no longer has does not count: this version gives it no value.
                    var other = existing.FirstOrDefault(b => b.IsActive && b.ColumnDefId == column.Id && produced.Contains(b.OutputCode))
                                    ?.OutputCode
                                ?? addedTo.GetValueOrDefault(column.Id);
                    if (other is not null)
                    {
                        throw TwoOutputsOneColumn(table.TableCode, column.Code, other, output.Code);
                    }

                    // A number in another unit of the same dimension is converted when it is stored; of another dimension it would be a wrong number.
                    // Only new pairs: a pair that exists stays, and the methodology page and the consistency check name it.
                    if (OutputColumnUnits.AreOfOtherDimension(outputUnitId, column.UnitId, catalog))
                    {
                        var place = await PlaceAsync(table, ct).ConfigureAwait(false);
                        if (await LeaveAsync(table, place, output, outputUnitId, column).ConfigureAwait(false))
                        {
                            continue;
                        }

                        throw OutputColumnUnits.Refusal(output.Code, outputUnitId, column.Code, column.UnitId, place, catalog);
                    }

                    // One number is stored for a row and a result: a second column of the table in another unit would show the number of the first.
                    if (table.Columns.FirstOrDefault(c => c.DataType == CellDataType.Calculated
                            && OutputColumnUnits.AreTwoUnits(c.UnitId, column.UnitId)
                            && existing.Concat(added).Any(b => b.IsActive && b.ColumnDefId == c.Id
                                                               && string.Equals(b.OutputCode, output.Code, StringComparison.OrdinalIgnoreCase)))
                        is { } first)
                    {
                        var place = await PlaceAsync(table, ct).ConfigureAwait(false);
                        if (await LeaveAsync(table, place, output, outputUnitId, column).ConfigureAwait(false))
                        {
                            continue;
                        }

                        throw OutputColumnUnits.SecondUnitRefusal(
                            output.Code, first.Code, first.UnitId, column.Code, column.UnitId, place, catalog);
                    }

                    addedTo[column.Id] = output.Code;
                    var binding = new CalculationBinding(table.TableDefId, column.Id, methodologyId, output.Code, ScriptOutputColumns.WholeTable);
                    bindings.Add(binding);
                    bound.Add(output.Code);
                    added.Add(binding);
                }
            }
        }

        return (added, [.. script.Outputs.Where(o => bound.Contains(o.Code)).Select(o => o.Code)], left, ofYear);
    }

    /// <summary>The table with the name of its template version, for a text.</summary>
    private async Task<BoundTable?> PlaceAsync(LiveTable table, CancellationToken ct)
        => (await bindings.ListBoundTablesAsync([table.TableDefId], ct).ConfigureAwait(false) ?? []).FirstOrDefault(t => t.TableDefId == table.TableDefId);

    /// <summary>What the version published last gave to which tables.</summary>
    private async Task<EarlierPublication> ReadEarlierAsync(int methodologyId, CancellationToken ct)
    {
        var last = (await methodologies.GetPublishedVersionsAsync(methodologyId, ct).ConfigureAwait(false) ?? [])
            .OrderByDescending(v => v.EffectiveFrom).ThenByDescending(v => v.Id).FirstOrDefault();
        if (last is null || await methodologies.GetScriptAsync(last.Id, ct).ConfigureAwait(false) is not { } stored)
        {
            return new EarlierPublication([], []);
        }

        // Only the tables are asked, so an import that is not resolved here does not matter.
        var script = ScriptCompiler.Compile(stored.Text, new ScriptCompileOptions(stored.NumericMode, stored.IsLibrary)).Script;
        return new EarlierPublication(
            [.. (await methodologies.GetOutputsAsync(last.Id, ct).ConfigureAwait(false)).Select(o => (o.Code.ToUpperInvariant(), o.UnitId))],
            script is null ? [] : [.. ScriptOutputColumns.RowTables(script)]);
    }

    private sealed record EarlierPublication(HashSet<(string Output, int UnitId)> Outputs, IReadOnlyList<TableRef> Tables)
    {
        public bool Gave(string output, int? unitId, LiveTable table)
            => unitId is { } unit
               && Outputs.Contains((output.ToUpperInvariant(), unit))
               && ScriptOutputColumns.NamesTable(Tables, table.TemplateCode, table.TableCode);
    }

    private static BusinessRuleException TwoOutputsOneColumn(string table, string column, string bound, string output)
        => new(
            "ECR-CALC-0422",
            $"Column {column} of table {table} already takes output {bound}; output {output} cannot be bound to the same column.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.twoOutputsOneColumn",
                ["table"] = table,
                ["column"] = column,
                ["bound"] = bound,
                ["output"] = output,
            });

    /// <summary>
    /// ✎ fx-calc-subject-recalc-triggers (AC-1): ребра <c>cfg.RegistryUse</c> скрипта версії — те саме, що пише публікація
    /// (<see cref="MaterializeAsync"/> з <see cref="ScriptMaterializeOptions.Publish"/>), для шляхів, які публікують версію
    /// поза обробником публікації (провізія, імпорт). Без ребер штамп складу й «Де використано» версії не бачили б довідників.
    /// </summary>
    /// <param name="versionId">Версія.</param>
    /// <param name="methodologyId">Methodology: the tables it is bound to give the lookup columns.</param>
    /// <param name="script">Скомпільований скрипт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task WriteRegistryUsesAsync(int versionId, int methodologyId, CompiledScript script, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        return ReplaceRegistryUsesAsync(versionId, methodologyId, script, [], hold: true, ct);
    }

    /// <summary>A published script must not read a retired registry field (<c>RetiredFieldGuard</c>).</summary>
    private async Task RefuseRetiredFieldReadsAsync(
        int versionId, int methodologyId, CompiledScript script, IReadOnlyList<LiveTable> rowTables, bool hold,
        CancellationToken ct)
    {
        var sourceReads = SourceDocumentFieldReads.Of(ScriptRegistryScopes.Roots(script));
        if (!script.NeedsRegistries && script.Imports.Count == 0 && sourceReads.Count == 0)
        {
            return;
        }

        var bound = await bindings.ListAsync(methodologyId, ct).ConfigureAwait(false) ?? [];
        var tables = bound.Select(b => b.TableDefId).Concat(rowTables.Select(t => t.TableDefId)).Distinct().ToList();
        IReadOnlyList<LookupColumn> columns = tables.Count == 0 ? [] : await bindings.ListLookupColumnsAsync(tables, ct).ConfigureAwait(false);
        columns =
        [
            .. columns,
            .. await MethodologyRegistryUseBuilder.HeaderLookupsAsync(methodologyId, script, tables, bindings, ct).ConfigureAwait(false),
        ];
        var reader = (await methodologies.FindByVersionAsync(versionId, ct).ConfigureAwait(false))?.Code ?? "script";
        await RetiredFieldGuard.RefuseAsync(
            registries!,
            shapes =>
            [
                (reader, [.. RegistryReadResolver.FieldReads(
                        RegistryReadScopeBuilder.Of(script), columns, shapes, script.IsLibrary, shapes.Codes),
                    .. sourceReads]),
            ],
            ct,
            hold: hold).ConfigureAwait(false);
    }

    private async Task ReplaceRegistryUsesAsync(
        int versionId, int methodologyId, CompiledScript script, IReadOnlyList<LiveTable> rowTables, bool hold,
        CancellationToken ct)
    {
        if (registries is not null)
        {
            await RefuseRetiredFieldReadsAsync(versionId, methodologyId, script, rowTables, hold, ct).ConfigureAwait(false);
        }

        if (registryUses is null || registries is null)
        {
            return;
        }

        // The tables of this publication count too: their bindings are not saved yet.
        var (uses, readsCallerEntries) = await MethodologyRegistryUseBuilder
            .OfScriptAsync(versionId, methodologyId, script, rowTables, bindings, registries, ct)
            .ConfigureAwait(false);
        await registryUses.ReplaceMethodologyUsesAsync(versionId, uses, ct).ConfigureAwait(false);
        if (script.IsLibrary)
        {
            await registryUses
                .AddImporterUsesAsync(methodologyId, [.. uses.Select(u => u.RegistryDefId).Distinct()], readsCallerEntries, ct)
                .ConfigureAwait(false);
        }
    }
}
