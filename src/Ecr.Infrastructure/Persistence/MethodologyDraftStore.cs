// src/Ecr.Infrastructure/Persistence/MethodologyDraftStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IMethodologyDraftStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class MethodologyDraftStore(EcrDbContext db) : IMethodologyDraftStore
{
    /// <summary>
    /// Стеля вибірки дочірніх записів версії.
    /// </summary>
    /// <remarks>
    /// Та сама межа, що й у <see cref="MethodologyStore"/>, і з тієї ж
    /// причини: помилка в даних без неї виглядала б як повільність.
    /// </remarks>
    private const int MaxChildren = 10_000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListActiveIdsAsync(CancellationToken ct)
        => await db.Methodologies
            .AsNoTracking()
            .Where(m => m.IsActive)
            .OrderBy(m => m.Code)
            .Select(m => m.Id)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Methodology?> FindByCodeAsync(string code, CancellationToken ct)
        => await db.Methodologies
            .AsNoTracking()
            // ⚠ Із версіями: компілятор скриптів вибирає версію бібліотеки на дату (`VersionOn`); без них
            // жодна бібліотека не знаходилась би в реальній базі.
            .Include(m => m.Versions)
            .FirstOrDefaultAsync(m => m.Code == code, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void AddMethodology(Methodology methodology) => db.Methodologies.Add(methodology);

    /// <inheritdoc />
    public async Task<Methodology?> FindAsync(int methodologyId, CancellationToken ct)
        => await db.Methodologies
            .Include(m => m.Versions)
            .FirstOrDefaultAsync(m => m.Id == methodologyId, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ <c>Include</c> без <c>AsSplitQuery</c>: потрібен саме ОДИН запит —
    /// рядок <c>RD-06</c> вимірюється числом звернень, і розділений запит дав
    /// би два там, де замір чекає одного. Версій на методологію одиниці, тож
    /// декартів добуток тут нічого не коштує (на відміну від
    /// <c>TemplateVersionStore</c>, де його і розділяють).
    /// </remarks>
    public async Task<IReadOnlyList<Methodology>> ListWithVersionsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);

        var query = db.Methodologies
            .AsNoTracking()
            .Include(m => m.Versions);

        // ⛔ Порожній набір — це «всі активні», а не «жодної». Саме на цьому
        // вже спіткнувся перелік один раз: щойно заведена методологія була
        // недосяжна з єдиного екрана, звідки на неї можна перейти.
        var filtered = methodologyIds.Count == 0
            ? query.Where(m => m.IsActive)
            : query.Where(m => methodologyIds.Contains(m.Id));

        return await filtered
            .OrderBy(m => m.Code)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Фільтра за станом тут НЕМАЄ — і саме цим порт відрізняється від
    /// <see cref="MethodologyStore.GetPublishedVersionsAsync"/>. Конфігуратор
    /// показує те, що можна правити, а правити можна тільки чернетку.
    /// </remarks>
    public async Task<IReadOnlyList<MethodologyVersion>> GetAllVersionsAsync(
        int methodologyId, CancellationToken ct)
        => await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => v.MethodologyId == methodologyId)
            .OrderBy(v => v.Version)
            .ThenBy(v => v.Id)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Відстежувана навмисно: саме через цю версію домен дозволяє правку
    /// формул, і <c>AsNoTracking</c> зробив би зміну формули нікуди не
    /// збереженою.
    /// </remarks>
    public async Task<MethodologyVersion?> FindVersionAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyVersions
            .FirstOrDefaultAsync(v => v.Id == methodologyVersionId, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MethodologyFormula?> FindFormulaAsync(
        int methodologyVersionId, string code, CancellationToken ct)
        => await db.MethodologyFormulas
            .FirstOrDefaultAsync(
                f => f.MethodologyVersionId == methodologyVersionId && f.Code == code, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyConstant>> GetConstantsByCodeAsync(
        int methodologyVersionId, string code, CancellationToken ct)
        => await db.MethodologyConstants
            .Where(c => c.MethodologyVersionId == methodologyVersionId && c.Code == code)
            .OrderBy(c => c.Id)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MethodologyRule?> FindRuleAsync(
        int methodologyVersionId, string code, CancellationToken ct)
        => await db.MethodologyRules
            .FirstOrDefaultAsync(
                r => r.MethodologyVersionId == methodologyVersionId && r.Code == code, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MethodologyCategoryRule?> FindCategoryRuleAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyCategoryRules
            .FirstOrDefaultAsync(r => r.MethodologyVersionId == methodologyVersionId, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(MethodologyCategoryRule rule) => db.MethodologyCategoryRules.Add(rule);

    /// <inheritdoc />
    public void Remove(MethodologyCategoryRule rule) => db.MethodologyCategoryRules.Remove(rule);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologySubstance>> GetSubstancesTrackedAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologySubstances
            .Where(s => s.MethodologyVersionId == methodologyVersionId)
            .OrderBy(s => s.Ordinal)
            .ThenBy(s => s.SubstanceEntryId)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologySubstanceRow>> ListSubstanceRowsAsync(
        int methodologyVersionId, CancellationToken ct)
        => await (
                from substance in db.MethodologySubstances.AsNoTracking()
                join entry in db.RegistryEntries.AsNoTracking() on substance.SubstanceEntryId equals entry.Id
                where substance.MethodologyVersionId == methodologyVersionId
                orderby substance.Ordinal, substance.SubstanceEntryId
                select new MethodologySubstanceRow(
                    substance.SubstanceEntryId, substance.Ordinal, entry.Code, entry.RegistryDefId, entry.IsDeleted))
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(MethodologySubstance substance) => db.MethodologySubstances.Add(substance);

    /// <inheritdoc />
    public void Remove(MethodologySubstance substance) => db.MethodologySubstances.Remove(substance);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyCategory>> GetCategoriesTrackedAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyCategories
            .Where(c => c.MethodologyVersionId == methodologyVersionId)
            .OrderBy(c => c.Ordinal)
            .ThenBy(c => c.Id)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Групування робить база (одне звернення), за її зіставленням — без регістру. Варіантів однієї
    /// категорії, що різняться лише регістром, усередині версії немає (замір Land, 2026-11-01).
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, int>> CountConstantsByCategoryAsync(
        int methodologyVersionId, CancellationToken ct)
    {
        var rows = await db.MethodologyConstants
            .AsNoTracking()
            .Where(c => c.MethodologyVersionId == methodologyVersionId && c.Category != null)
            .GroupBy(c => c.Category!)
            .Select(g => new { Category = g.Key, Count = g.Count() })
            .OrderBy(g => g.Category)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            result[row.Category] = result.GetValueOrDefault(row.Category) + row.Count;
        }

        return result;
    }

    /// <inheritdoc />
    public void Add(MethodologyCategory category) => db.MethodologyCategories.Add(category);

    /// <inheritdoc />
    public void Remove(MethodologyCategory category) => db.MethodologyCategories.Remove(category);

    /// <inheritdoc />
    public async Task<MethodologyRequiredInput?> FindRequiredInputAsync(
        int methodologyVersionId, int columnDefId, CancellationToken ct)
        => await db.MethodologyRequiredInputs
            .FirstOrDefaultAsync(
                r => r.MethodologyVersionId == methodologyVersionId && r.ColumnDefId == columnDefId, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MethodologyOutput?> FindOutputAsync(
        int methodologyVersionId, string code, CancellationToken ct)
        => await db.MethodologyOutputs
            .FirstOrDefaultAsync(
                o => o.MethodologyVersionId == methodologyVersionId && o.Code == code, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MethodologyTestCaseEntity?> FindTestCaseAsync(
        int methodologyVersionId, string code, CancellationToken ct)
        => await db.MethodologyTestCases
            .FirstOrDefaultAsync(
                t => t.MethodologyVersionId == methodologyVersionId && t.Code == code, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Без фільтра <c>IsActive</c> — на відміну від
    /// <see cref="MethodologyStore.GetRulesAsync"/>. Той обслуговує ПРОГІН і
    /// показує лише те, чим зіставляють; конфігуратор показує те, що правлять, а
    /// вимкнене правило, невидиме в редакторі, неможливо ні ввімкнути, ні
    /// назвати причиною порожнього розрахунку.
    /// </remarks>
    public async Task<IReadOnlyList<MethodologyRule>> GetAllRulesAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyRules
            .AsNoTracking()
            .Where(r => r.MethodologyVersionId == methodologyVersionId)
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.Id)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyRequiredInput>> GetAllRequiredInputsAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyRequiredInputs
            .AsNoTracking()
            .Where(r => r.MethodologyVersionId == methodologyVersionId)
            .OrderBy(r => r.ColumnDefId)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyTestCaseEntity>> GetTestCaseEntitiesAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyTestCases
            .AsNoTracking()
            .Where(t => t.MethodologyVersionId == methodologyVersionId)
            .OrderBy(t => t.Code)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(MethodologyFormula formula) => db.MethodologyFormulas.Add(formula);

    /// <inheritdoc />
    public void Add(MethodologyConstant constant) => db.MethodologyConstants.Add(constant);

    /// <inheritdoc />
    public void Add(MethodologyRule rule) => db.MethodologyRules.Add(rule);

    /// <inheritdoc />
    public void Add(MethodologyRequiredInput requiredInput) => db.MethodologyRequiredInputs.Add(requiredInput);

    /// <inheritdoc />
    public void Add(MethodologyOutput output) => db.MethodologyOutputs.Add(output);

    /// <inheritdoc />
    public void Add(MethodologyTestCaseEntity testCase) => db.MethodologyTestCases.Add(testCase);

    /// <inheritdoc />
    public void Remove(MethodologyFormula formula) => db.MethodologyFormulas.Remove(formula);

    /// <inheritdoc />
    public void Remove(MethodologyRequiredInput requiredInput) => db.MethodologyRequiredInputs.Remove(requiredInput);

    /// <inheritdoc />
    public void Add(MethodologyImport import) => db.MethodologyImports.Add(import);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetImportedMethodologyCodesAsync(
        int methodologyVersionId, CancellationToken ct)
        => await db.MethodologyImports
            .AsNoTracking()
            .Where(i => i.MethodologyVersionId == methodologyVersionId)
            .Join(db.Methodologies, i => i.ImportedMethodologyId, m => m.Id, (i, m) => m.Code)
            .OrderBy(code => code)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Два <c>SaveChanges</c>, а не один, і це не недогляд: дочірні записи
    /// посилаються на версію числом, тож їхній зовнішній ключ можна проставити
    /// лише після того, як база призначила ключ чернетці. Так само влаштований
    /// <see cref="TemplateVersionStore.CloneAsync"/>.
    /// </remarks>
    public async Task<int> SaveDraftAsync(
        MethodologyVersion draft, int? copyFromVersionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);

        db.MethodologyVersions.Add(draft);
        await SaveMappingDuplicatesAsync(ct).ConfigureAwait(false);

        if (copyFromVersionId is { } sourceId)
        {
            await CopyChildrenAsync(sourceId, draft.Id, ct).ConfigureAwait(false);
            await SaveMappingDuplicatesAsync(ct).ConfigureAwait(false);
        }

        return draft.Id;
    }

    /// <summary>
    /// ⛔ B158 (a3): збереження повз <see cref="UnitOfWork"/>, тож гонку за <c>UQ_MethodologyVersion</c> (два
    /// однакові номери одночасно) мапить тут — та сама відмова, що й перевірка агрегату, а не 500.
    /// </summary>
    private async Task SaveMappingDuplicatesAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.IsUniqueConstraintViolation(ex))
        {
            if (await MethodologyDuplicateKeys.TryMapAsync(db, ex, ct).ConfigureAwait(false) is { } mapped)
            {
                throw mapped;
            }

            throw;
        }
    }

    /// <summary>
    /// Переносить у чернетку **кожен** набір дочірніх записів версії-джерела.
    /// </summary>
    /// <param name="sourceVersionId">Версія-джерело.</param>
    /// <param name="targetVersionId">Чернетка, яка щойно дістала ключ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Перелік наборів має бути **повним**, і забутий набір не має симптому:
    /// клон без констант рахує тими самими виразами по порожніх коефіцієнтах,
    /// клон без тестів неможливо опублікувати взагалі (ФВ-9.12), клон без
    /// імпортів мовчки втрачає доступ до чужих формул. За повнотою стежить
    /// архітектурний сторож
    /// <c>Клон_версії_методології_переносить_кожен_набір_дочірніх_записів</c>:
    /// він звіряє цей метод із переліком сутностей, що мають
    /// <c>MethodologyVersionId</c>.
    ///
    /// ⚠ <c>calc.MethodologyDependency</c> сюди не входить і входити не може:
    /// ребро графа належить МЕТОДОЛОГІЇ, а не версії, і перебудовує його
    /// публікація за фактичними посиланнями виразів.
    ///
    /// ⚠ <c>AsNoTracking</c> на кожному читанні: джерело зараз розмножать у
    /// нові сутності, і відстежуваний оригінал EF сприйняв би за зміну — тобто
    /// клонування псувало б те, з чого клонує.
    /// </remarks>
    private async Task CopyChildrenAsync(int sourceVersionId, int targetVersionId, CancellationToken ct)
    {
        var ownerMethodologyId = await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => v.Id == targetVersionId)
            .Select(v => v.MethodologyId)
            .FirstAsync(ct)
            .ConfigureAwait(false);

        foreach (var source in await ChildrenAsync(
                     db.MethodologyFormulas.Where(f => f.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            var clone = new MethodologyFormula(
                targetVersionId, EcrCode.Create(source.Code), source.Expression);

            // ⛔ Тип ставиться до одиниці: `SetOutputUnit` відхиляє одиницю на
            // текстовому результаті, а типом за замовчуванням є число.
            clone.SetResultType(source.ResultType);

            if (source.OutputUnitId is { } unit)
            {
                clone.SetOutputUnit(unit);
            }

            // ⛔ Оголошений список аргументів переноситься теж, і <c>null</c>
            // переноситься як <c>null</c>. Клон без нього означав би, що звірка
            // пастки 2 (`ECR-CALC-0432`) мовчить у КОЖНІЙ новій редакції: список
            // є в опублікованій версії й зникає в тій, яку зараз правлять, —
            // тобто саме там, де описку в імені токена ще можна виправити.
            clone.SetArguments(source.ArgumentsCsv);

            // ⛔ HSE301 A3a (борг F6): область і видимість — теж вміст формули. Клон
            // без них повертав би Row-формулу до типового `Substance` — `M_t` знову
            // лягав би N разів, по разу на речовину, — і мовчки ховав би проміжні
            // значення, які методолог свідомо показав.
            clone.SetScope(source.Scope);
            clone.SetVisible(source.IsVisible);

            // ✎ version-copy-eval-order (рішення людини 04.12): `EvaluationOrder` ПЕРЕНОСИТЬСЯ. Раніше
            // клон скидав його в 0 (live: ECW_C05_04 V2 → V3), а чернетка з нулями вважається
            // «без порядку» (`MethodologyFormulaOrder.IsUnordered`). Публікація все одно перераховує
            // порядок заново (ФВ-9.4, `ApplyEvaluationOrderAsync`); формула, додана після копії,
            // дістає 0 і тягне за собою топологічний прохід чернетки.
            clone.SetEvaluationOrder(source.EvaluationOrder);
            db.MethodologyFormulas.Add(clone);
        }

        foreach (var source in await ChildrenAsync(
                     db.MethodologyConstants.Where(c => c.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologyConstants.Add(CopyConstant(source, targetVersionId));
        }

        foreach (var source in await ChildrenAsync(
                     // ✎ integ-ms-script-rules: виведені з умови скрипта правила не копіюються — їх виводить публікація клону
                     // з ЙОГО тексту (скопійоване виведене правило лишилося б від тексту джерела).
                     db.MethodologyRules.Where(r => r.MethodologyVersionId == sourceVersionId && !r.IsDerived), ct)
                     .ConfigureAwait(false))
        {
            var clone = new MethodologyRule(
                targetVersionId, EcrCode.Create(source.Code), source.MatchJson, source.Priority);

            // ⛔ Вимкнене правило лишається вимкненим. Конструктор вмикає
            // правило, і без цього рядка клон почав би зіставляти рядки, які
            // джерело свідомо не рахувало (ФВ-13.4).
            clone.SetActive(source.IsActive);

            db.MethodologyRules.Add(clone);
        }

        // ⛔ L-2: правило категорії константи — теж вміст версії. Клон без нього повертав би
        // 5.1/6.1 до `constantAmbiguous` на новій чернетці: константи з кількома категоріями
        // без ключа категорії не резолвляться.
        foreach (var source in await ChildrenAsync(
                     db.MethodologyCategoryRules.Where(r => r.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologyCategoryRules.Add(
                new MethodologyCategoryRule(targetVersionId, source.Expression, source.UpdatedAt));
        }

        // ⛔ Обов'язкові вхідні колонки — теж ВМІСТ версії (директива
        // «обов'язкові вхідні колонки методології»), і клон без них тихо
        // вимикає gate на новій чернетці: рядки зберігаються без перевірки,
        // яку методолог свідомо ввімкнув на джерелі. Сторож
        // `Клон_версії_методології_переносить_кожен_набір_дочірніх_записів`
        // саме тому й вимагає згадки кожного типу з `MethodologyVersionId`.
        foreach (var source in await ChildrenAsync(
                     db.MethodologyRequiredInputs.Where(r => r.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologyRequiredInputs.Add(new MethodologyRequiredInput(
                targetVersionId, source.ColumnDefId, source.Severity, source.HintL10n));
        }

        foreach (var source in await ChildrenAsync(
                     db.MethodologyImports.Where(i => i.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologyImports.Add(new MethodologyImport(
                targetVersionId, source.ImportedMethodologyId, ownerMethodologyId));
        }

        foreach (var source in await ChildrenAsync(
                     db.MethodologySubstances.Where(s => s.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologySubstances.Add(new MethodologySubstance(
                targetVersionId, source.SubstanceEntryId, source.Ordinal));
        }

        // ⛔ План CONST-CATEGORY: перелік категорій — вміст версії. Клон без нього не дав би записати жодної
        // константи з категорією (422 «категорії немає в переліку») у новій редакції.
        foreach (var source in await ChildrenAsync(
                     db.MethodologyCategories.Where(c => c.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            var clone = new MethodologyCategory(targetVersionId, source.Code, source.Ordinal);
            clone.Describe(source.Description, source.Ordinal, source.IsRetired);
            db.MethodologyCategories.Add(clone);
        }

        foreach (var source in await ChildrenAsync(
                     db.MethodologyOutputs.Where(o => o.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            var clone = new MethodologyOutput(
                targetVersionId, EcrCode.Create(source.Code), source.UnitId, source.Ordinal);

            // ⛔ HSE301 A3a (борг F6): типове `true` у конструкторі — поведінка до
            // D-176; вихід «раз на рядок» мусить лишитися таким і в клоні.
            clone.SetPerSubstance(source.IsPerSubstance);

            db.MethodologyOutputs.Add(clone);
        }

        // MS01: таблиці, які читає скрипт. Матеріалізуються зі скрипта, але клон мусить мати їх
        // одразу: перерахунок шукає методології-читачі за цими рядками, а не за текстом.
        foreach (var source in await ChildrenAsync(
                     db.MethodologyReadTables.Where(t => t.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(targetVersionId, source.TableCode));
        }

        // ✎ D-568: поля власної таблиці, які читає скрипт, — з тієї ж причини (прохід читача шукає за рядками).
        foreach (var source in await ChildrenAsync(
                     db.MethodologyReadFields.Where(f => f.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(targetVersionId, source.FieldCode, source.OtherMonths));
        }

        foreach (var source in await ChildrenAsync(
                     db.MethodologyTestCases.Where(t => t.MethodologyVersionId == sourceVersionId), ct)
                     .ConfigureAwait(false))
        {
            db.MethodologyTestCases.Add(new MethodologyTestCaseEntity(
                targetVersionId, source.Code, source.InputJson, source.ExpectedJson, source.Tolerance));
        }
    }

    /// <summary>Читає дочірні записи версії-джерела.</summary>
    /// <typeparam name="TChild">Тип дочірньої сутності.</typeparam>
    /// <param name="source">Запит, уже звужений до версії-джерела.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Записи джерела.</returns>
    /// <remarks>
    /// ⚠ Звуження робить ВИКЛИК, а не помічник. Спільний інтерфейс «дочірній
    /// запис версії» довелося б оголосити в домені заради читання в
    /// інфраструктурі — тобто вписати в модель предметної області подробицю
    /// однієї вибірки.
    /// <para>
    /// ⚠ Порядок за <c>Id</c> — порядок створення в джерелі: клон вставляє
    /// копії в тому самому порядку, а на стелі <c>Take</c> бере ті самі
    /// записи, а не довільну вибірку плану (EF 10102). Обмеження
    /// <see cref="Domain.Abstractions.Entity{TId}"/> — не нова залежність
    /// домену, а наявний базовий тип усіх восьми наборів.
    /// </para>
    /// </remarks>
    private static async Task<List<TChild>> ChildrenAsync<TChild>(
        IQueryable<TChild> source, CancellationToken ct)
        where TChild : Domain.Abstractions.Entity<int>
        => await source
            .AsNoTracking()
            .OrderBy(c => c.Id)
            .Take(MaxChildren)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Копіює константу, не втрачаючи ні виду, ні нерозібраного рядка.</summary>
    /// <param name="source">Константа джерела.</param>
    /// <param name="targetVersionId">Чернетка.</param>
    /// <returns>Копію константи.</returns>
    /// <remarks>
    /// ⛔ Розібране число копіюється **числом**, а не через рядок. Дорога
    /// «decimal → текст → decimal» виглядає рівноцінною і не є нею: значення
    /// коефіцієнта емісії — те, за що система відповідає перед регулятором, і
    /// проводити його через розбір заради однаковості коду означало б поставити
    /// числа звіту в залежність від форматування.
    ///
    /// ⚠ Нерозібраний рядок при <c>Kind = Numeric</c> (<c>'-'</c>, <c>''</c>)
    /// переноситься як є: він і в джерелі лишався таким, щоб публікація його
    /// назвала, а не щоб хтось підставив нуль.
    /// </remarks>
    private static MethodologyConstant CopyConstant(MethodologyConstant source, int targetVersionId)
    {
        var code = EcrCode.Create(source.Code);

        var clone = source.Kind == ConstantKind.Numeric
            ? Numeric(source, targetVersionId, code)
            : MethodologyConstant.OfText(
                targetVersionId, code, source.TextValue ?? string.Empty, source.Kind);

        clone.SetScope(source.Category, source.SubstanceEntryId);
        clone.SetValidity(source.ValidFrom, source.ValidTo);
        clone.SetSource(source.Source);

        return clone;
    }

    /// <summary>Копія числової константи — розібраної або ні.</summary>
    /// <param name="source">Константа джерела.</param>
    /// <param name="targetVersionId">Чернетка.</param>
    /// <param name="code">Код константи.</param>
    /// <returns>Копію.</returns>
    private static MethodologyConstant Numeric(
        MethodologyConstant source, int targetVersionId, EcrCode code)
        => source is { Value: { } value, UnitId: { } unit }
            ? new MethodologyConstant(targetVersionId, code, value, unit)
            : MethodologyConstant.FromImport(
                targetVersionId, code, source.TextValue, ConstantKind.Numeric, source.UnitId);
}

