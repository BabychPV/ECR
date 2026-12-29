using System.Collections.Frozen;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Expressions;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Graph;
using Ecr.Expressions.Parsing;
using RegistryForms = Ecr.Expressions.Evaluation.RegistryForms;

namespace Ecr.Application.Templates;

/// <summary>
/// Дванадцять перевірок публікації (02b §12).
/// </summary>
/// <remarks>
/// ⚠ Виконуються **ВСІ** до першої публікації версії, і публікація або
/// проходить цілком, або відхиляється з переліком проблем. Зупинка на першій
/// помилці змусила б користувача публікувати версію десятки разів,
/// виправляючи по одній.
///
/// Чому саме тут, а не в рантаймі: помилка типу або одиниці, виявлена під час
/// нічного перерахунку, — це неправильні числа у звіті, які хтось помітить
/// через місяць на звірці. Виявлена при публікації — це червоний екран
/// конфігуратора, який виправляють за хвилину.
/// </remarks>
public static class PublishChecks
{
    /// <summary>
    /// Живі таблиці версії: аркуш не видалений і таблиця не видалена.
    /// </summary>
    /// <param name="sheets">Аркуші версії.</param>
    /// <remarks>
    /// ⛔ Одне місце на всі обходи структури при публікації (аудит 2026-09-16,
    /// §4.1). До цього `version.Sheets.SelectMany(s => s.Tables)` писалося
    /// шість разів і НІ РАЗУ не фільтрувало `IsDeleted` на рівні аркуша чи
    /// таблиці — фільтрувалися лише формули й колонки.
    /// `DeleteTableDefHandler`/`DeleteSheetDefHandler` ставлять
    /// <c>IsDeleted = true</c> БЕЗ каскаду на дітей, тож перевірка публікації
    /// працювала над «мертвою» структурою і псувала це в обидва боки одразу:
    /// формули видаленої таблиці проганялися через
    /// <c>CheckExpression</c>/<c>TypeChecker</c>/<c>UnitChecker</c> і
    /// обґрунтовано відхиляли публікацію через вміст, який користувач вважає
    /// видаленим (надто суворо), а <c>GetColumnType</c>/<c>GetColumnUnit</c>
    /// резолвили посилання на видалену колонку у справжній тип замість помилки
    /// про мертве посилання (надто дозволяюче).
    ///
    /// ⚠ Так само, як це вже робить <c>MetadataCache.LoadAsync</c> на рівні SQL:
    /// публікація і рантайм мусять бачити ту саму структуру, інакше версія
    /// публікується за одним набором правил, а рахується за іншим.
    /// </remarks>
    public static IEnumerable<TableDef> LiveTables(IEnumerable<SheetDef> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);

        return sheets
            .Where(s => !s.IsDeleted)
            .SelectMany(s => s.Tables)
            .Where(t => !t.IsDeleted);
    }

    /// <summary>Перевіряє всі формули версії.</summary>
    /// <param name="version">Версія, що публікується.</param>
    /// <param name="formulaEngine">Рушій — розбір і топологічний порядок.</param>
    /// <param name="typeContext">Джерело типів; <c>null</c> — перевірка типів пропускається.</param>
    /// <param name="unitContext">Джерело одиниць; <c>null</c> — перевірка одиниць пропускається.</param>
    /// <returns>Перелік проблем; порожній — версію можна публікувати.</returns>
    public static IReadOnlyList<ExpressionDiagnostic> Run(
        TemplateVersion version,
        IFormulaEngine formulaEngine,
        ITypeContext? typeContext = null,
        IUnitContext? unitContext = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);

        var diagnostics = new List<ExpressionDiagnostic>();
        var snapshot = Snapshot(version);

        var tables = LiveTables(snapshot.Sheets).ToDictionary(t => t.Id);

        var nodes = new List<FormulaNode>();

        // ⛔ P-4 (аудит 2026-11-10): виробники комірок — той самий індекс, що й у рантаймі (L2b,
        // `RecalculationPlanBuilder.ProducerIndex`), а не перебір формул таблиці на кожну залежність.
        var live = new Dictionary<int, (TableDef Table, FormulaDef Formula)>();
        foreach (var liveTable in tables.Values)
        {
            foreach (var liveFormula in liveTable.Formulas.Where(f => !f.IsDeleted))
            {
                live.TryAdd(liveFormula.Id, (liveTable, liveFormula));
            }
        }

        var producers = new Dictionary<int, Recalculation.RecalculationPlanBuilder.ProducerIndex>();
        var scope = new ExpressionScope(formulaEngine, snapshot, typeContext, unitContext);

        foreach (var table in tables.Values)
        {
            var rowKeys = Recalculation.FormulaOutputs.RowKeysOf(table);
            foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
            {
                // ⛔ Перевірки одного виразу винесені в `CheckExpression` і
                // викликаються ЗВІДСИ. Редактор виразів (`ФВ-9.15a`) кличе той
                // самий метод: інакше «перевірка при введенні» і публікація
                // були б двома реалізаціями одного переліку, і редактор світив
                // би зеленим те, що публікація відхилить.
                var checkResult = CheckExpression(
                    formula.Expression,
                    formula.Dialect,
                    new ExpressionSite(table.Id, RowKeyOf(rowKeys, formula), formula.ColumnDefId),
                    scope,
                    diagnostics);

                if (checkResult is null)
                {
                    continue;
                }

                var dependencies = checkResult.Dependencies;

                nodes.Add(new FormulaNode(
                    formula.Id, table.Id, formula.Scope, formula.ColumnDefId, formula.RowDefId,
                    DependsOn(formula, dependencies, tables, live, producers)));
            }
        }

        // 4, 6. Ациклічність графа і обчислення EvaluationOrder.
        // Версія без формул не має чого впорядковувати — і це не «все гаразд
        // за замовчуванням», а відсутність предмета перевірки.
        if (nodes.Count == 0)
        {
            return diagnostics;
        }

        var ordering = formulaEngine.BuildEvaluationOrder(nodes);
        if (!ordering.IsSuccess)
        {
            diagnostics.Add(Ecr.Expressions.Graph.CycleDescription.Diagnostic(ordering.CyclePath));
        }
        else
        {
            // Порядок фіксується ПРИ ПУБЛІКАЦІЇ, а не будується щоразу в
            // рантаймі: сортувати граф на кожен запит — витрата, якої бюджет
            // не передбачає (ФВ-9.4).
            //
            // ⛔ P-4: словник замість `SelectMany(...).FirstOrDefault` на кожен id (O(формул²)). Перша формула з id —
            // як і було (`TryAdd`, видалені теж); лічильник росте лише для знайдених.
            var byId = new Dictionary<int, FormulaDef>();
            foreach (var candidate in tables.Values.SelectMany(t => t.Formulas))
            {
                byId.TryAdd(candidate.Id, candidate);
            }

            var order = 0;
            foreach (var id in ordering.Order)
            {
                if (byId.TryGetValue(id, out var formula))
                {
                    formula.SetEvaluationOrder(order++);
                }
            }
        }

        return diagnostics;
    }

    /// <summary>
    /// Розкриті залежності всіх формул версії — для <c>cfg.FormulaDependency</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Таблиця залежностей не наповнювалася НІЧИМ. Наслідок мовчазний і
    /// найгірший з можливих: граф залежностей порожній, тож каскадний
    /// перерахунок не бачить похідних комірок — числа лишаються старими без
    /// жодної помилки на екрані (<c>A7-63</c>).
    ///
    /// ⚠ Розбір повторюється, а не переиспользовується з <see cref="Run"/>.
    /// Публікація — рідкісна операція, а зчепити збереження з перевіркою
    /// означало б, що жодну з них не можна змінити окремо. Ціна — один
    /// зайвий розбір на публікацію.
    ///
    /// ⚠ Діапазони тут уже РОЗКРИТІ в конкретні <c>RowKey</c>, і саме ці ключі
    /// читає рантайм (<c>PublishedRangeExpander</c>, ФВ-0.2): тому зміна порядку
    /// рядків після публікації не змінює результат. Порядок ребер
    /// (<c>SortOrder</c>) — частина контракту: за ним рантайм знаходить пробіг
    /// кожного посилання, тож змінювати обхід тут без зміни
    /// <c>PublishedRanges</c> не можна.
    /// </remarks>
    /// <param name="version">Версія, що публікується.</param>
    /// <param name="formulaEngine">Рушій — розбір виразів і обхід AST.</param>
    /// <returns>Залежності, готові до збереження.</returns>
    public static IReadOnlyList<FormulaDependency> Dependencies(
        TemplateVersion version, IFormulaEngine formulaEngine)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);

        var snapshot = Snapshot(version);

        var tables = LiveTables(snapshot.Sheets).ToDictionary(t => t.Id);

        var result = new List<FormulaDependency>();

        foreach (var table in tables.Values)
        {
            var rowKeys = Recalculation.FormulaOutputs.RowKeysOf(table);
            foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
            {
                var parsed = formulaEngine.Parse(formula.Expression, formula.Dialect);

                // Непридатний вираз сюди не доходить: публікація вже
                // відхилена `Run`. Але метод має бути придатним і окремо —
                // мовчазний `NullReferenceException` при збереженні гірший
                // за пропущену формулу.
                if (parsed.Expression is null)
                {
                    continue;
                }

                // ⚠ Колонка формули передається так само, як у `Run`. Без неї
                // плейсхолдер `{Month}` не резолвився, і збережений граф
                // МОВЧКИ втрачав ребра саме тих формул, які пишуться на
                // місячну колонку, — перевірка публікації їх бачила, а
                // каскадний перерахунок уже ні.
                var extraction = formulaEngine.ExtractDependencies(
                    parsed.Expression,
                    snapshot,
                    new DependencyContext(table.Id, RowKeyOf(rowKeys, formula), formula.ColumnDefId));

                var edges = extraction.Dependencies
                    .Select(dependency => FormulaDependency.ForFormula(
                        formula.Id,
                        dependency.DependsOnKind,
                        dependency.TableDefId,
                        dependency.RowKey,
                        dependency.ColumnDefId,
                        dependency.FilterJson,
                        dependency.PeriodOffset,
                        dependency.SortOrder))
                    .ToList();

                // ✎ no-hardcode PR3: таблиця / довідник R читання DOCVALUE — на ребрі шаблону-джерела (id ставить збереження).
                if (edges.Exists(e => e.DependsOnKind == FormulaDependency.SourceDocumentKind))
                {
                    var formulaId = formula.Id;
                    SourceTableReads.Attach(
                        edges,
                        SourceTableReads.Of(parsed.Expression.Root),
                        (template, sortOrder) => FormulaDependency.ForFormula(
                            formulaId, FormulaDependency.SourceDocumentKind, null, template, null, null, null, sortOrder));
                }

                result.AddRange(edges);
            }
        }

        return result;
    }

    /// <summary>Формули, від яких залежить ця — для топологічного порядку.</summary>
    private static List<int> DependsOn(
        FormulaDef formula,
        IReadOnlyList<FormulaDependencyRef> dependencies,
        Dictionary<int, TableDef> tables,
        Dictionary<int, (TableDef Table, FormulaDef Formula)> live,
        Dictionary<int, Recalculation.RecalculationPlanBuilder.ProducerIndex> producers)
    {
        var result = new List<int>();

        foreach (var dependency in dependencies)
        {
            if (dependency.TableDefId is not { } tableId
                || !tables.TryGetValue(tableId, out var table))
            {
                continue;
            }

            // ⛔ МІЖПЕРІОДНА залежність не є ребром порядку: минулий
            // період уже порахований, і чекати на нього нікому не треба.
            //
            // ⚠ Без цього рядка дві формули, що читають одна одну ЗА МИНУЛИЙ
            // період, виглядали б циклом і не публікувалися — при тому, що
            // це звичайна форма перехідного залишку.
            if (dependency.PeriodOffset is not (null or 0)
                && dependency.DependsOnKind != Ecr.Expressions.Binding.DependencyExtractor.KindCrossPeriodAbsolute)
            {
                continue;
            }

            // Формула залежить від формули, якщо читає комірку, яку та
            // обчислює. Без цього ребра баланс порахувався б раніше за суми,
            // з яких він складається.
            //
            // ⛔ Сама формула З ПЕРЕЛІКУ НЕ ВИКЛЮЧАЄТЬСЯ. Тут стояло
            // `f.Id != formula.Id`, і цей фільтр робив дві речі водночас:
            // ховав справжнє самопосилання (формула читає те, що сама
            // пише — це цикл) і випадково рятував законне міжперіодне
            // посилання на власну колонку. Друге тепер закриває перевірка
            // зсуву вище, а перше має бути видним (ФВ-9.4).
            //
            // ⛔ P-4 (аудит 2026-11-10): кандидати — з індексу виробників таблиці (будується раз на таблицю), а не
            // перебір усіх формул таблиці з лінійним пошуком рядка на кожну залежність. `Candidates` віддає їх у
            // порядку `TableDef.Formulas` і з остаточною перевіркою `FormulaOutputs.Produces`; саму формулу НЕ
            // виключає (самопосилання лишається циклом, ФВ-9.4).
            if (!producers.TryGetValue(table.Id, out var index))
            {
                producers[table.Id] = index = Recalculation.RecalculationPlanBuilder.ProducerIndex.Build(table, live);
            }

            foreach (var candidate in index.Candidates(dependency.RowKey, dependency.ColumnDefId))
            {
                result.Add(candidate.Id);
            }
        }

        return result;
    }

    /// <summary>
    /// Ключ рядка формули — те саме визначення, що й у рантаймі.
    /// </summary>
    /// <remarks>
    /// ⚠ Правило «що обчислює формула» винесене в
    /// <see cref="Recalculation.FormulaOutputs"/>: воно потрібне і тут, при
    /// побудові топологічного порядку, і в рантаймі, при побудові зворотного
    /// індексу. Дві копії розійшлися б на першій правці, і розбіжність була б
    /// видима лише як неправильне число.
    /// </remarks>
    private static string? RowKeyOf(Dictionary<int, string> rowKeys, FormulaDef formula)
        => formula.RowDefId is { } rowId ? rowKeys.GetValueOrDefault(rowId) : null;

    /// <summary>
    /// Перевірки ОДНОГО виразу — рівно ті й рівно в тому порядку, які
    /// застосовує публікація (<c>02b</c> §12, пункти 1–3, 5, 7–12).
    /// </summary>
    /// <remarks>
    /// ⛔ Метод існує заради ОДНОГО твердження: «редактор показує ті самі
    /// зауваження на тих самих позиціях, що й публікація» (<c>ФВ-9.15a</c>).
    /// Друга реалізація цього переліку розійшлася б із першою на першій же
    /// правці, і розбіжність була б видима не як помилка, а як довіра до
    /// зеленого редактора, після якого публікація відмовляє.
    ///
    /// ⚠ Тут НЕМАЄ перевірок 4 і 6 — ациклічності графа і порядку обчислення.
    /// Це не пропуск: цикл є властивістю ВЕРСІЇ, а не виразу. Один вираз не
    /// містить у собі відповіді на питання, чи утворює він цикл із рештою, і
    /// вдавати цю відповідь означало б обіцяти те, чого перевірка не робить.
    /// </remarks>
    /// <param name="expression">Текст виразу.</param>
    /// <param name="dialect">Діалект (<c>D-113</c>).</param>
    /// <param name="site">Місце виразу в структурі: таблиця, рядок, колонка.</param>
    /// <param name="scope">Оточення перевірки: рушій, таблиці, контексти.</param>
    /// <param name="diagnostics">Куди складати зауваження.</param>
    /// <returns>
    /// Розібраний вираз і його залежності; <c>null</c> — вираз не розібрався,
    /// і решта перевірок безпредметна.
    /// </returns>
    public static ExpressionCheckResult? CheckExpression(
        string expression,
        ExpressionDialect dialect,
        ExpressionSite site,
        ExpressionScope scope,
        List<ExpressionDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(diagnostics);

        // 1, 7, 8. Синтаксис, наявність функції в діалекті, кількість і типи
        // аргументів; плюс заборонені в діалекті посилання.
        var parsed = scope.FormulaEngine.Parse(expression, dialect);
        diagnostics.AddRange(parsed.Diagnostics);

        if (parsed.Expression is null)
        {
            return null;
        }

        var root = parsed.Expression.Root;

        // ✎ RC5: глибина вкладеності — межа СТЕКА обчислення (96 рівнів). Формулу,
        // яку обчислювач однаково не порахує, відхиляємо тут, з поясненням, а не
        // віддаємо автору мовчазне #BUDGET у готовому документі. Плаский ланцюг
        // глибини не додає (обчислювач обходить лівий гребінь циклом), тож довга
        // сума без вкладених дужок цим не зачіпається.
        if (Ecr.Expressions.Evaluation.ExpressionNesting.Diagnose(root) is { } tooDeep)
        {
            diagnostics.Add(tooDeep);
            return null;
        }

        // 11. Предикат динамічного діапазону — без заборонених конструкцій.
        // ⚠ Не потребує ані структури, ані контекстів: працює завжди.
        PredicateValidator.Validate(root, diagnostics);

        // 2, 5, 12. Резолвінг посилань, розкриття діапазонів у списки RowKey,
        // заборона конкретного RowKey для RowMode = Dynamic.
        //
        // ⛔ Обхід AST робить РУШІЙ (`H-3`), а не власний екземпляр
        // `DependencyExtractor` тут. Доти і редактор, і публікація тримали по
        // своєму — тобто по власній відповіді на питання «від чого залежить
        // формула»; розійшовшись, вони давали б різні зауваження на той самий
        // текст, а `ФВ-9.15a` тримається саме на їхній тотожності.
        //
        // ⚠ Без знімка структури ці три перевірки ПРОПУСКАЮТЬСЯ — саме так, як
        // пропускаються типи й одиниці без своїх контекстів. Редактор без
        // версії шаблону перевіряє лише те, що можна перевірити без неї, і
        // порожній перелік тоді означає «синтаксис цілий», а не «все гаразд».
        IReadOnlyList<FormulaDependencyRef> dependencies = [];

        if (scope.Structure is { } structure && site.TableDefId is { } tableDefId)
        {
            var extraction = scope.FormulaEngine.ExtractDependencies(
                parsed.Expression,
                structure,
                new DependencyContext(tableDefId, site.RowKey, site.ColumnDefId));

            dependencies = extraction.Dependencies;
            diagnostics.AddRange(extraction.Diagnostics);

            // F332: a formula takes stored cells, and a methodology's result is not stored in one.
            if (!scope.IsRule)
            {
                diagnostics.AddRange(scope.ResultReads(structure).Find(root, site));
            }
        }

        // 3. Типи сумісні в кожній операції.
        if (scope.TypeContext is { } typeContext)
        {
            // A name without a table is a column of the table of the expression, as in the calculation.
            var types = typeContext is SnapshotTypeContext ofVersion && site.TableDefId is { } typesOf ? ofVersion.OfTable(typesOf) : typeContext;
            new TypeChecker().Check(root, types, diagnostics);
        }

        // 9, 10. Одиниці сумісні або є явний CONVERT.
        if (scope.UnitContext is { } unitContext)
        {
            var columnUnits = unitContext is SnapshotUnitContext ofVersion && site.TableDefId is { } unitsOf ? ofVersion.OfTable(unitsOf) : unitContext;
            new UnitChecker().Check(root, columnUnits, diagnostics);
        }

        return new ExpressionCheckResult(parsed.Expression, dependencies);
    }

    /// <summary>Знімок структури версії — для резолвера посилань і типів.</summary>
    /// <param name="version">Версія, що публікується.</param>
    public static TemplateVersionSnapshot Snapshot(TemplateVersion version)
    {
        var columns = new Dictionary<int, ColumnDef>();
        var rows = new Dictionary<(int TableDefId, string RowKey), RowDef>();

        // ⛔ І тут фільтр той самий (аудит §4.1): знімок живить резолвер
        // посилань і типів, тож колонка видаленої таблиці, що потрапила в
        // `ColumnsById`, робить посилання на неї «дійсним» — саме той бік
        // дефекту, який був НАДТО ДОЗВОЛЯЮЧИМ.
        foreach (var table in LiveTables(version.Sheets))
        {
            foreach (var column in table.Columns.Where(c => !c.IsDeleted))
            {
                columns[column.Id] = column;
            }

            foreach (var row in table.Rows.Where(r => !r.IsDeleted))
            {
                rows[(table.Id, row.RowKeyValue)] = row;
            }
        }

        return new TemplateVersionSnapshot(
            version.Id, version.PresentationRevision, version.Sheets, columns, rows)
        {
            // ⛔ Було відсутнє ЗОВСІМ: `HeaderFields` — `init`-властивість із
            // дефолтом `[]`, і виклик конструктора вище її не встановлював,
            // тож знімок публікації завжди бачив ПОРОЖНІЙ перелік полів шапки
            // — навіть якщо `version.HeaderFields` реально мав записи.
            // Наслідок той самий мовчазний клас дефекту, що вже документують
            // `ECR-TMPL-4226` і `A7-63` нижче: `HDR("code")` з неіснуючим
            // кодом публікувався без зауваження і в рантаймі рахувався як
            // Null (`DependencyExtractor.Visit`, гілка `SymbolKind.Header`,
            // не мала звідки взяти перелік полів, щоб код перевірити).
            //
            // ⚠ Фільтр `!IsDeleted` — той самий, яким уже живиться
            // `MetadataCache.LoadAsync` (`Caching/MetadataCache.cs`, сьомий
            // запит): публікація і рантайм мусять бачити ту саму шапку,
            // інакше версія публікується за одним переліком полів, а
            // резолвиться в рантаймі за іншим.
            HeaderFields = [.. version.HeaderFields.Where(f => !f.IsDeleted)],
        };
    }

    /// <summary>
    /// Перевіряє ПРАВИЛА версії: суперечливі рівні (<c>ФВ-5.10</c>) і
    /// обов'язкові колонки без покриття (<c>ФВ-5.11</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Обидві перевірки названі вимогами і не існували. Знайдено матрицею
    /// трасування: вимоги лишалися непокритими, і спроба знайти для них тест
    /// показала, що перевіряти нічого — <see cref="Run"/> дивиться лише на
    /// формули. Наслідок точно той, від якого вимоги застерігають:
    /// суперечність виявляється в рантаймі, коли оператор уже не може
    /// зберегти рядок і не розуміє чому.
    ///
    /// ⚠ Окремий метод, а не гілка всередині <see cref="Run"/>: той потребує
    /// рушія формул і контекстів типів, а ці дві перевірки — самої лише
    /// структури. Зшити їх означало б вимагати рушій там, де він не потрібен.
    /// </remarks>
    /// <param name="version">Версія, що публікується.</param>
    /// <returns>Перелік проблем; порожній — правила несуперечливі.</returns>
    public static IReadOnlyList<ExpressionDiagnostic> CheckRules(TemplateVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);

        var diagnostics = new List<ExpressionDiagnostic>();

        foreach (var table in LiveTables(version.Sheets))
        {
            CheckSeverityConflicts(table, diagnostics);
            CheckRequiredCoverage(table, diagnostics);
        }

        return diagnostics;
    }

    /// <summary>
    /// Перевірки САМОЇ СТРУКТУРИ, яким не потрібен рушій виразів: версія без
    /// жодного аркуша і обчислювана колонка без джерела значення.
    /// </summary>
    /// <param name="version">Версія, що публікується.</param>
    /// <param name="boundColumnIds">
    /// Колонки, до яких прив'язаний вихід методології
    /// (<c>cfg.CalculationBinding</c>, <b>активні</b> прив'язки). <c>null</c> —
    /// «жодної»; це найсуворіше значення, а не пропуск перевірки, тому
    /// замовчування нічого не послаблює. Прив'язки не належать графу версії
    /// (<c>TableDef</c> не має навігації на них), тож єдиний спосіб дізнатися
    /// про них — отримати перелік ззовні; обробник бере його з
    /// <c>ICalculationBindingStore</c>.
    /// </param>
    /// <remarks>
    /// ⛔ Цієї перевірки не було ні в домені (<see cref="TemplateVersion.Publish"/>
    /// свідомо лише перемикає стан — валідація цілісності відбувається ДО
    /// виклику, ФВ-2.9), ні на сервері. Версія з нулем аркушів публікувалася
    /// кодом <c>204</c> — виміряно живим прогоном (директива №09 §6.5, `S-09`).
    ///
    /// ⚠ Порожня версія — не помилка виразу, тому перевірка стоїть окремо від
    /// <see cref="Run"/>: там немає жодної формули, над якою можна було б
    /// звітувати позицію. <c>Position</c>/<c>Length</c> — <c>0</c>/<c>1</c>,
    /// як і в діагностиці циклу графа, коли проблема не належить одному місцю
    /// в тексті виразу.
    /// </remarks>
    public static IReadOnlyList<ExpressionDiagnostic> CheckStructure(
        TemplateVersion version, IReadOnlySet<int>? boundColumnIds = null)
    {
        ArgumentNullException.ThrowIfNull(version);

        if (!version.Sheets.Any(s => !s.IsDeleted))
        {
            return
            [
                new ExpressionDiagnostic(
                    "ECR-TMPL-0422",
                    $"Версію {version.Version} неможливо опублікувати: у ній немає жодного аркуша. " +
                    "Публікація без структури не має сенсу — рахувати нічим.",
                    0, 1),
            ];
        }

        var diagnostics = new List<ExpressionDiagnostic>();

        foreach (var table in LiveTables(version.Sheets))
        {
            CheckComputedColumns(table, boundColumnIds, diagnostics);
            CheckFixedTableRows(table, diagnostics);
            CheckHeaderGroups(table, diagnostics);
            CheckRowDefaults(table, diagnostics);
        }

        return diagnostics;
    }

    /// <summary>
    /// ✎ B175: дефолти комірок рядка посилаються на колонки КОДОМ; після видалення/«перейменування» (видалити +
    /// завести з іншим кодом) колонки чи зміни її на обчислювану код більше не розв'язується — і в опублікованій
    /// (незмінній) версії дефолт мовчки зник би. Тому публікація відмовляє, доки дефолти рядка не виправлено.
    /// </summary>
    private static void CheckRowDefaults(TableDef table, List<ExpressionDiagnostic> diagnostics)
    {
        foreach (var row in table.Rows.Where(r => !r.IsDeleted && r.CellDefaults.Count > 0))
        {
            foreach (var columnCode in row.CellDefaults.Keys)
            {
                var column = table.Columns.FirstOrDefault(
                    c => !c.IsDeleted && string.Equals(c.Code, columnCode, StringComparison.Ordinal));
                if (column is not null && !column.IsComputed && column.DataType != CellDataType.Unit)
                {
                    continue;
                }

                diagnostics.Add(new ExpressionDiagnostic(
                    ErrorCodes.TemplateInvalid,
                    $"Дефолт рядка «{row.RowKeyValue}» таблиці {table.Code} посилається на колонку «{columnCode}», якої "
                    + "вже немає (або вона не приймає дефолт). Виправте дефолти рядка перед публікацією.",
                    0,
                    1,
                    "err.ECR-TMPL-0422.rowDefaultColumnMissing",
                    new Dictionary<string, string>
                    {
                        ["tableCode"] = table.Code,
                        ["rowKey"] = row.RowKeyValue,
                        ["columnCode"] = columnCode,
                    }));
            }
        }
    }

    /// <summary>
    /// Колонки-приймачі активних зв'язків <c>Rollup</c> версії — джерело значення для
    /// <c>ECR-TMPL-4226</c> (FP-5).
    /// </summary>
    /// <param name="version">Версія зі структурою.</param>
    /// <param name="relations">Зв'язки версії (<c>ListTableRelationsAsync</c>).</param>
    /// <returns><c>Id</c> колонок, у які пише Rollup.</returns>
    /// <remarks>
    /// ⛔ Прохід «від першого обличчя» 2026-10-11, P2. Приймач Rollup мусить бути колонкою
    /// <c>Formula</c> («рахує система», D-230: ручний ввід відмовляє <c>ECR-CELL-4221</c>), а
    /// публікація вимагала для кожної <c>Formula</c>-колонки формулу шаблону чи прив'язку методології
    /// (<c>ECR-TMPL-4226</c>) — приймач Rollup не мав жодного з двох, і єдиним обходом була фіктивна
    /// формула <c>0</c>. Джерело значення такої колонки — сам зв'язок (<c>RelationRecalculator</c>),
    /// тож він рівноправний із формулою й прив'язкою.
    ///
    /// ⚠ Лише АКТИВНІ зв'язки виду Rollup, і лише ті, чий <c>MapJson</c> розбирається й вказує колонку
    /// цієї версії: зв'язок, що нікуди не пише, нічого не джерелить, а відмова розбору — справа
    /// <c>RelationSpecValidator</c> на збереженні зв'язку, не цієї перевірки.
    /// </remarks>
    public static IReadOnlySet<int> RollupTargetColumnIds(
        TemplateVersion version, IReadOnlyList<TableRelationDef> relations)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(relations);

        var tables = LiveTables(version.Sheets).ToDictionary(t => t.Id);
        var ids = new HashSet<int>();

        foreach (var relation in relations.Where(r => r.IsActive && r.RelationKind == TableRelationKind.Rollup))
        {
            var spec = RelationSpecParser.ParseRollup(relation.MapJson);
            if (!spec.IsOk || !tables.TryGetValue(relation.TargetTableDefId, out var table))
            {
                continue;
            }

            var column = table.Columns.FirstOrDefault(c =>
                !c.IsDeleted && string.Equals(c.Code, spec.Value!.TargetColumn, StringComparison.Ordinal));

            if (column is not null)
            {
                ids.Add(column.Id);
            }
        }

        return ids;
    }

    /// <summary>Довідники, на які вказують живі <c>Lookup</c>-колонки й <c>Lookup</c>-поля шапки версії.</summary>
    /// <param name="version">Версія зі структурою.</param>
    /// <returns>Різні <c>Id</c> довідників.</returns>
    public static IReadOnlyCollection<int> LookupRegistryIds(TemplateVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);

        var ids = LiveTables(version.Sheets)
            .SelectMany(t => t.Columns)
            .Where(c => !c.IsDeleted && c.DataType == CellDataType.Lookup && c.LookupRegistryDefId is not null)
            .Select(c => c.LookupRegistryDefId!.Value)
            .Concat(version.HeaderFields
                .Where(f => !f.IsDeleted && f.DataType == CellDataType.Lookup && f.LookupRegistryDefId is not null)
                .Select(f => f.LookupRegistryDefId!.Value));

        return [.. ids.Distinct()];
    }

    /// <summary>
    /// ✎ no-hardcode PR11: коди довідників, які називають літералом функції довідників (<c>REG*</c>, <c>ROW.*</c>) живі формули
    /// й активні правила версії — ребра <see cref="DependencyExtractor.KindRegistry"/> без таблиці (той самий видобувач, що пише
    /// <c>cfg.RegistryUse</c>). Замінює перелік «виведених» кодів у коді: довідник, якого немає, — це дані, а не константа.
    /// </summary>
    /// <param name="version">Версія зі структурою.</param>
    /// <param name="formulaEngine">Рушій формул (розбір і видобування залежностей).</param>
    /// <returns>Коди без регістру; нерозібрані вирази пропускаються (їх відхиляє синтаксична перевірка).</returns>
    public static IReadOnlySet<string> MentionedRegistryCodes(TemplateVersion version, IFormulaEngine formulaEngine)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);

        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        TemplateVersionSnapshot? snapshot = null;
        foreach (var table in LiveTables(version.Sheets))
        {
            var texts = table.Formulas.Where(f => !f.IsDeleted).Select(f => (f.Expression, f.Dialect))
                .Concat(table.ValidationRules.Where(r => r.IsActive).Select(r => (r.Expression, Dialect: ExpressionDialect.Template)));
            foreach (var (text, dialect) in texts)
            {
                if (formulaEngine.Parse(text, dialect).Expression is not { } parsed)
                {
                    continue;
                }

                snapshot ??= Snapshot(version);
                var extraction = formulaEngine.ExtractDependencies(parsed, snapshot, new DependencyContext(table.Id, null, null));
                foreach (var dependency in extraction.Dependencies)
                {
                    if (dependency.DependsOnKind == DependencyExtractor.KindRegistry
                        && dependency.TableDefId is null
                        && !string.IsNullOrWhiteSpace(dependency.RowKey))
                    {
                        codes.Add(dependency.RowKey);
                    }
                }
            }
        }

        return codes;
    }

    /// <summary>
    /// ✎ P4: живі формули й активні правила версії, що називають довідник (те саме «ціле слово», що в остаточному видаленні
    /// довідника), — готові зауваження <c>expr.registryUnknown</c>; застосовні, коли довідника вже немає.
    /// </summary>
    /// <param name="version">Версія зі структурою.</param>
    /// <param name="registryCode">Код довідника.</param>
    /// <remarks>Видалені формули клону (<c>IsDeleted</c>) не обчислюються, тож і не заважають.</remarks>
    public static IReadOnlyList<ExpressionDiagnostic> FindRegistryMentions(TemplateVersion version, string registryCode)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(registryCode);

        var word = Registries.Deletion.RegistryDeletionHandler.WordPattern(registryCode);
        var diagnostics = new List<ExpressionDiagnostic>();
        foreach (var table in LiveTables(version.Sheets))
        {
            var texts = table.Formulas.Where(f => !f.IsDeleted).Select(f => f.Expression)
                .Concat(table.ValidationRules.Where(r => r.IsActive).Select(r => r.Expression));
            foreach (var match in texts.Select(text => word.Match(text)).Where(m => m.Success))
            {
                diagnostics.Add(new ExpressionDiagnostic(
                    ExpressionErrors.Unresolved,
                    $"Table {table.Code}: registry \"{registryCode}\" does not exist.",
                    match.Index,
                    match.Length,
                    "expr.registryUnknown",
                    new Dictionary<string, string> { ["registry"] = registryCode }));
            }
        }

        return diagnostics;
    }

    /// <summary>
    /// RC16-2: <c>Lookup</c>-колонка чи поле шапки вказує на довідник, якого немає або який неактивний
    /// (<c>ECR-TMPL-0422</c>, <c>lookupRegistryUnknown</c> / <c>headerFieldLookupRegistryUnknown</c>).
    /// </summary>
    /// <param name="version">Версія зі структурою.</param>
    /// <param name="usableRegistryIds">Довідники, що існують і активні (з тих, на які посилається версія).</param>
    /// <remarks>
    /// ⛔ У <c>cfg.ColumnDef</c> зовнішнього ключа на довідник немає, тож без цієї перевірки версія з висячою ціллю
    /// публікувалась, а випадний список колонки лишався порожнім у кожному документі. Названо колонку/поле й
    /// <c>Id</c> довідника (без інших відомостей про нього).
    /// </remarks>
    /// <returns>Зауваження публікації; порожньо - усе гаразд.</returns>
    public static IReadOnlyList<ExpressionDiagnostic> CheckLookupRegistries(
        TemplateVersion version, IReadOnlySet<int>? usableRegistryIds)
    {
        ArgumentNullException.ThrowIfNull(version);

        var diagnostics = new List<ExpressionDiagnostic>();

        // R16-1 (RC17): Lookup без довідника (висяче значення з бази, створеної до CK) - діагностика, а не мовчання.
        // usableRegistryIds == null - існування довідників не перевіряється (збирання без сховища довідників).
        foreach (var table in LiveTables(version.Sheets))
        {
            foreach (var column in table.Columns.Where(c =>
                !c.IsDeleted && c.DataType == CellDataType.Lookup && c.LookupRegistryDefId is null))
            {
                diagnostics.Add(new ExpressionDiagnostic(
                    "ECR-TMPL-0422",
                    $"Колонка {table.Code}.{column.Code} типу Lookup не має довідника.",
                    0,
                    1,
                    "err.ECR-TMPL-0422.lookupRegistryRequired",
                    new Dictionary<string, string> { ["columnCode"] = $"{table.Code}.{column.Code}" }));
            }
        }

        foreach (var field in version.HeaderFields.Where(f =>
            !f.IsDeleted && f.DataType == CellDataType.Lookup && f.LookupRegistryDefId is null))
        {
            diagnostics.Add(new ExpressionDiagnostic(
                "ECR-TMPL-0422",
                $"Поле шапки {field.Code} типу Lookup не має довідника.",
                0,
                1,
                "err.ECR-TMPL-0422.headerFieldLookupRegistryRequired",
                new Dictionary<string, string> { ["headerFieldCode"] = field.Code }));
        }

        if (usableRegistryIds is null)
        {
            return diagnostics;
        }

        foreach (var table in LiveTables(version.Sheets))
        {
            foreach (var column in table.Columns.Where(c =>
                !c.IsDeleted && c.DataType == CellDataType.Lookup
                && c.LookupRegistryDefId is { } id && !usableRegistryIds.Contains(id)))
            {
                var registryId = column.LookupRegistryDefId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

                diagnostics.Add(new ExpressionDiagnostic(
                    "ECR-TMPL-0422",
                    $"Колонка {table.Code}.{column.Code}: довідника {registryId} немає або він неактивний.",
                    0,
                    1,
                    "err.ECR-TMPL-0422.lookupRegistryUnknown",
                    new Dictionary<string, string>
                    {
                        ["columnCode"] = $"{table.Code}.{column.Code}",
                        ["registryDefId"] = registryId,
                    }));
            }
        }

        foreach (var field in version.HeaderFields.Where(f =>
            !f.IsDeleted && f.DataType == CellDataType.Lookup
            && f.LookupRegistryDefId is { } id && !usableRegistryIds.Contains(id)))
        {
            var registryId = field.LookupRegistryDefId!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            diagnostics.Add(new ExpressionDiagnostic(
                "ECR-TMPL-0422",
                $"Поле шапки {field.Code}: довідника {registryId} немає або він неактивний.",
                0,
                1,
                "err.ECR-TMPL-0422.headerFieldLookupRegistryUnknown",
                new Dictionary<string, string>
                {
                    ["headerFieldCode"] = field.Code,
                    ["registryDefId"] = registryId,
                }));
        }

        return diagnostics;
    }

    /// <summary>
    /// ✎ R-3 (D-478): родина типу зберігання — рівно як у <c>rpt.usp_GenerateStableViews</c>
    /// (<c>05-rpt-views.sql</c>: <c>CASE cd.DataType WHEN 0 THEN 0 WHEN 3 THEN 3 WHEN 4 THEN 4 WHEN 5 THEN 5 WHEN 7 THEN 7 ELSE 1 END</c>).
    /// Змінюєш одне — зміни й друге (сторож <c>StableViewTypeFamilyTests</c>).
    /// </summary>
    /// <param name="type">Тип даних колонки.</param>
    /// <returns>Номер родини.</returns>
    public static int StorageFamily(CellDataType type) => type switch
    {
        CellDataType.String => 0,
        CellDataType.Bool => 3,
        CellDataType.Date => 4,
        CellDataType.Lookup => 5,
        CellDataType.Unit => 7,
        _ => 1, // Int, Decimal, Formula, Calculated — число
    };

    /// <summary>
    /// ✎ R-3 (рішення PO 11.11, D-478): код колонки, що вже є в опублікованих/застарілих версіях того самого шаблону
    /// (той самий аркуш і таблиця за кодом), не може перейти в ІНШУ родину типу зберігання — інакше стабільна вʼюха
    /// SSRS зробила б колонку <c>nvarchar</c> і прибрала <c>&lt;Код&gt;_Id</c> (<c>ECR-TMPL-0422</c>,
    /// <c>columnTypeFamilyChanged</c>). Наявний конфлікт (у минулих версіях уже кілька родин) нову версію не блокує,
    /// якщо вона бере одну з наявних родин.
    /// </summary>
    /// <remarks>Коди порівнюються без урахування регістру: SQL групує за зіставленням бази (CI).</remarks>
    /// <param name="version">Чернетка зі структурою.</param>
    /// <param name="published">Типи колонок опублікованих/застарілих версій того самого шаблону.</param>
    /// <returns>Зауваження публікації; порожньо — усе гаразд.</returns>
    public static IReadOnlyList<ExpressionDiagnostic> CheckColumnTypeFamilies(
        TemplateVersion version, IReadOnlyList<PublishedColumnType> published)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(published);

        var diagnostics = new List<ExpressionDiagnostic>();
        if (published.Count == 0)
        {
            return diagnostics;
        }

        var byCode = published
            .GroupBy(p => (Sheet: p.SheetCode.ToUpperInvariant(), Table: p.TableCode.ToUpperInvariant(), Column: p.ColumnCode.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var sheet in version.Sheets.Where(s => !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted))
            {
                foreach (var column in table.Columns.Where(c => !c.IsDeleted))
                {
                    var key = (sheet.Code.ToUpperInvariant(), table.Code.ToUpperInvariant(), column.Code.ToUpperInvariant());
                    if (!byCode.TryGetValue(key, out var before)
                        || before.Any(p => StorageFamily(p.DataType) == StorageFamily(column.DataType)))
                    {
                        continue;
                    }

                    var path = $"{sheet.Code}.{table.Code}.{column.Code}";
                    var was = string.Join(", ", before
                        .GroupBy(p => p.DataType)
                        .OrderBy(g => g.Key)
                        .Select(g => $"{g.Key} ({string.Join(", ", g.Select(p => p.Version).Distinct(StringComparer.Ordinal).Take(3))})"));
                    diagnostics.Add(new ExpressionDiagnostic(
                        "ECR-TMPL-0422",
                        $"Колонка {path}: в опублікованих версіях шаблону — {was}, тут — {column.DataType}. Інша родина типу "
                        + "зламала б стабільну вʼюху SSRS; залиште тип або додайте колонку з новим кодом.",
                        0,
                        1,
                        "err.ECR-TMPL-0422.columnTypeFamilyChanged",
                        new Dictionary<string, string>
                        {
                            ["columnPath"] = path,
                            ["publishedTypes"] = was,
                            ["newType"] = column.DataType.ToString(),
                        }));
                }
            }
        }

        return diagnostics;
    }

    /// <summary>
    /// PRMG: вираз (формула таблиці або правило валідації таблиці) з формою <c>REG*</c> (<c>REGFIELD</c>, <c>REGFIND</c>,
    /// <c>REGONE</c>, <c>REGSUM</c>, <c>REGAVG</c>, <c>REGMIN</c>, <c>REGMAX</c>, <c>REGCOUNT</c>), у чиїх аргументах є
    /// посилання на колонку, що має ціллю ГРУПУ типів дозволів, не публікується (<c>ECR-TMPL-0422</c>,
    /// <c>lookupGroupNoRegistryForms</c>).
    /// </summary>
    /// <param name="version">Версія зі структурою.</param>
    /// <param name="groupRegistryIds">Серед цілей версії - ідентифікатори прихованих реєстрів груп.</param>
    /// <param name="formulaEngine">Рушій - розбір виразів (той самий кеш розбору, що й у решти перевірок публікації).</param>
    /// <remarks>
    /// ⛔ Реєстр групи порожній, а комірка тримає id запису реєстру-ЧЛЕНА (шапка типу): форми <c>REG*</c> читають поле запису за
    /// реєстром ЦІЛІ колонки, тож над групою дали б порожній результат без помилки. У v1 це відмова на публікації (розширення -
    /// брати реєстр із запису).
    ///
    /// ⚠ Перевірка йде по AST (<c>Parser</c> + <c>ReferenceResolver</c>), а не по тексту: посилання на колонку впізнається в
    /// усіх формах, які резолвить рантайм (<c>[Код]</c> без урахування регістру, <c>[Таблиця.Код]</c>, <c>[Аркуш.Таблиця.Код]</c>,
    /// <c>[Таблиця.Рядок.Код]</c>, <c>{Month}</c> у формулі місячної колонки, посилання в предикаті рядків і в умовах вкладених
    /// форм), а також з ІНШОЇ таблиці. Текст у рядкових літералах і лексема <c>REGSUM(</c> у літералі форм не утворюють.
    /// Хибнопозитив: посилання на колонку-групу ПОЗА аргументами форми <c>REG*</c> (наприклад, <c>REGSUM(...) + [Група]</c>)
    /// не відхиляється - форма її не читає. Вираз, що не розібрався, тут мовчки пропускається: синтаксис звітує перевірка
    /// виразів (формули) і рантайм (правила, <c>ECR-VAL-RULE</c>), нової помилки ця перевірка не додає.
    /// Правило, прив'язане до колонки-групи (<c>ColumnDefId</c>), з будь-якою формою <c>REG*</c> відхиляється: його значення -
    /// сама комірка колонки. Неактивне правило не перевіряється: воно не виконується.
    /// </remarks>
    /// <returns>Зауваження публікації; порожньо - усе гаразд.</returns>
    public static IReadOnlyList<ExpressionDiagnostic> CheckGroupLookupFormulas(
        TemplateVersion version, IReadOnlySet<int> groupRegistryIds, IFormulaEngine formulaEngine)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(groupRegistryIds);
        ArgumentNullException.ThrowIfNull(formulaEngine);

        var diagnostics = new List<ExpressionDiagnostic>();
        if (groupRegistryIds.Count == 0)
        {
            return diagnostics;
        }

        var liveTables = LiveTables(version.Sheets).ToList();

        // Усі живі колонки версії (імена для зауважень) і колонки-групи УСІЄЇ версії: форма в одній таблиці може читати
        // колонку іншої.
        var columnNames = new Dictionary<int, (string TableCode, string Code)>();
        var groupColumns = new HashSet<int>();
        foreach (var table in liveTables)
        {
            foreach (var column in table.Columns.Where(c => !c.IsDeleted))
            {
                columnNames[column.Id] = (table.Code, column.Code);
                if (column.DataType == CellDataType.Lookup && column.LookupRegistryDefId is { } id && groupRegistryIds.Contains(id))
                {
                    groupColumns.Add(column.Id);
                }
            }
        }

        if (groupColumns.Count == 0)
        {
            return diagnostics;
        }

        var resolver = new ReferenceResolver(Snapshot(version));

        // ⚠ Нерозібраний вираз тут МОВЧКИ пропускається (root is null) - і це безпечно лише через ПОРЯДОК воріт у
        // `PublishTemplateVersionHandler.Handle`: `PublishChecks.Run` (синтаксис формул) і `RuleExpressionChecks.Check` (V-19, правила)
        // йдуть РАНІШЕ і відхиляють нерозібраний вираз помилкою розбору, зауваження зливаються в один 0422 publishRejected.
        // Тест порядку: `Нерозібрана_формула_над_колонкою_групи_відхиляється_помилкою_розбору_а_не_цією_перевіркою`.
        // Переставляти ворота так, щоб ця перевірка йшла ПЕРЕД Run/RuleExpressionChecks, не можна.
        var entries = new List<(TableDef Table, FormulaDef? Formula, ValidationRule? Rule, ExpressionScan Scan)>();
        foreach (var table in liveTables)
        {
            var rowKeys = Recalculation.FormulaOutputs.RowKeysOf(table);
            foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
            {
                var root = formulaEngine.Parse(formula.Expression, formula.Dialect).Expression?.Root;
                if (root is not null)
                {
                    entries.Add((table, formula, null, ScanRegistryForms(root, resolver, table.Id, RowKeyOf(rowKeys, formula), formula.ColumnDefId)));
                }
            }

            // Правила валідації таблиці: форма REG* над колонкою-групою (посилання в аргументах) або правило, прив'язане до
            // колонки-групи (ColumnDefId). Рантайм (TableValidation) читає поле запису за реєстром ЦІЛІ колонки - для групи це
            // порожній реєстр, тож правило мовчки не спрацювало б.
            foreach (var rule in table.ValidationRules.Where(r => r.IsActive))
            {
                var root = formulaEngine.Parse(rule.Expression, ExpressionDialect.Template).Expression?.Root;
                if (root is not null)
                {
                    entries.Add((table, null, rule, ScanRegistryForms(root, resolver, table.Id, null, null)));
                }
            }
        }

        // PG-P3b №1: транзитивне замикання. Колонка, у чиїй формулі є БУДЬ-ЯКЕ посилання на колонку-групу (або на вже похідну
        // колонку), сама вважається похідною від групи: `B = [A_group]` копіює id запису, і `REGFIELD([B], ...)` читав би його за
        // порожнім реєстром групи так само, як над самою A. Значення - джерело (колонка-група), від якої колонка походить.
        // Ітеративно до нерухомої точки: цикли A <-> B скінченні (кожна колонка позначається один раз).
        var flagged = groupColumns.ToDictionary(c => c, c => c);
        bool changed;
        do
        {
            changed = false;
            foreach (var (_, formula, _, scan) in entries)
            {
                if (formula?.ColumnDefId is not { } target || flagged.ContainsKey(target))
                {
                    continue;
                }

                foreach (var referenced in scan.AllColumns)
                {
                    if (flagged.TryGetValue(referenced, out var origin))
                    {
                        flagged[target] = origin;
                        changed = true;
                        break;
                    }
                }
            }
        }
        while (changed);

        var reportedDerived = new HashSet<int>();
        foreach (var (_, _, rule, scan) in entries)
        {
            var hits = scan.FormColumns.Where(flagged.ContainsKey).ToList();
            if (rule?.ColumnDefId is { } bound && scan.HasRegistryForm && groupColumns.Contains(bound) && !hits.Contains(bound))
            {
                hits.Add(bound);
            }

            foreach (var column in hits)
            {
                var (tableCode, code) = columnNames[column];
                var where = rule is null ? string.Empty : $" у правилі {rule.Code}";
                if (groupColumns.Contains(column))
                {
                    diagnostics.Add(GroupLookupDiagnostic(
                        $"Колонка {tableCode}.{code} має ціллю групу дозволів: форми REG*{where} над нею не підтримуються.",
                        $"{tableCode}.{code}"));
                }
                else if (reportedDerived.Add(column))
                {
                    var (sourceTable, sourceCode) = columnNames[flagged[column]];
                    diagnostics.Add(GroupLookupDiagnostic(
                        $"Колонка {tableCode}.{code} походить від колонки-групи дозволів {sourceTable}.{sourceCode} (її формула посилається на неї): форми REG*{where} над нею не підтримуються.",
                        $"{tableCode}.{code}"));
                }
            }
        }

        return diagnostics;
    }

    private static ExpressionDiagnostic GroupLookupDiagnostic(string message, string columnCode)
        => new(
            "ECR-TMPL-0422",
            message,
            0,
            1,
            "err.ECR-TMPL-0422.lookupGroupNoRegistryForms",
            new Dictionary<string, string> { ["columnCode"] = columnCode });

    /// <summary>
    /// Імена форм довідників шаблону, що їх перевіряє <see cref="CheckGroupLookupFormulas"/>: УСІ функції реєстру діалекту
    /// шаблонів з префіксом <c>REG</c> (без урахування регістру - як у <c>FunctionRegistry</c>). Перелік береться з реєстру, а не
    /// зашитий: нова <c>REG*</c>-функція потрапляє під заборону автоматично (PG-P3b №2; сторож -
    /// <c>PublishGroupLookupFormulasTests.Перелік_форм_REG_береться_з_реєстру_функцій</c>).
    /// </summary>
    public static IReadOnlySet<string> GuardedRegistryFormNames => RegistryFormNames;

    private static readonly FrozenSet<string> RegistryFormNames =
        Ecr.Expressions.Functions.FunctionRegistry.Names
            .Where(n => n.StartsWith("REG", StringComparison.OrdinalIgnoreCase))
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Результат обходу виразу: чи є форма <c>REG*</c>; колонки, на які посилаються АРГУМЕНТИ форм; усі колонки, на які
    /// посилається вираз (для транзитивного замикання).
    /// </summary>
    private sealed record ExpressionScan(bool HasRegistryForm, IReadOnlyList<int> FormColumns, IReadOnlyList<int> AllColumns);

    /// <summary>
    /// Обхід AST (ітеративний - глибину вкладеності тримає окрема перевірка, а не стек цього методу): шукає виклики форм
    /// <c>REG*</c> і колонки-групи, на які посилаються їхні аргументи на будь-якій глибині, зокрема в предикатах рядків.
    /// </summary>
    private static ExpressionScan ScanRegistryForms(
        AstNode root,
        ReferenceResolver resolver,
        int tableDefId,
        string? rowKey,
        int? columnDefId)
    {
        var hasForm = false;
        var hits = new List<int>();
        var all = new List<int>();
        var stack = new Stack<(AstNode Node, bool UnderForm)>();
        stack.Push((root, false));

        while (stack.Count > 0)
        {
            var (node, underForm) = stack.Pop();
            switch (node)
            {
                case FunctionNode function:
                    var isForm = RegistryFormNames.Contains(function.Name);
                    hasForm |= isForm;
                    foreach (var argument in function.Arguments)
                    {
                        stack.Push((argument, underForm || isForm));
                    }

                    break;

                case UnaryNode unary:
                    stack.Push((unary.Operand, underForm));
                    break;

                case BinaryNode binary:
                    stack.Push((binary.Right, underForm));
                    stack.Push((binary.Left, underForm));
                    break;

                case ConditionalNode conditional:
                    stack.Push((conditional.WhenFalse, underForm));
                    stack.Push((conditional.WhenTrue, underForm));
                    stack.Push((conditional.Condition, underForm));
                    break;

                case CellReferenceNode reference:
                    if (resolver.Resolve(reference, tableDefId, rowKey, null, columnDefId) is { } resolved)
                    {
                        if (!all.Contains(resolved.ColumnDefId))
                        {
                            all.Add(resolved.ColumnDefId);
                        }

                        if (underForm && !hits.Contains(resolved.ColumnDefId))
                        {
                            hits.Add(resolved.ColumnDefId);
                        }
                    }

                    if (reference.Row is RowSelector.Predicate predicate)
                    {
                        stack.Push((predicate.Condition, underForm));
                    }

                    break;

                default:
                    break;
            }
        }

        return new ExpressionScan(hasForm, hits, all);
    }

    /// <summary>
    /// Активна прив'язка до методології без опублікованої версії (<c>ECR-CALC-0422</c>,
    /// <c>bindingMethodologyNotPublished</c>) — одне зауваження на методологію.
    /// </summary>
    /// <param name="unpublished">
    /// Активні прив'язки колонок цієї версії до методологій без опублікованої версії
    /// (<c>ICalculationBindingStore.ListBindingsToUnpublishedMethodologiesAsync</c>).
    /// </param>
    /// <remarks>
    /// ⛔ Land-регресія 2026-10-07 (D-R2): публікація приймала такі прив'язки, а далі
    /// ВЕСЬ перерахунок документа падав («bound to a table but has no published version»,
    /// <c>MethodologyResolver</c>) — не рахувалася жодна методологія, навіть опублікована.
    /// Відмова, а не попередження: рушій і далі кидає, тож попередження лише відклало б
    /// падіння до першого перерахунку, а виправляється воно просто — опублікувати
    /// методологію або вимкнути прив'язку (вимкнена нічого не рахує).
    /// </remarks>
    public static IReadOnlyList<ExpressionDiagnostic> CheckBindingMethodologiesPublished(
        IReadOnlyList<UnpublishedMethodologyBinding> unpublished)
    {
        ArgumentNullException.ThrowIfNull(unpublished);

        return [.. unpublished
            .GroupBy(b => b.MethodologyId)
            .OrderBy(g => g.First().MethodologyCode, StringComparer.Ordinal)
            .Select(g =>
            {
                var code = g.First().MethodologyCode;
                var sample = string.Join(
                    ", ",
                    g.Take(5).Select(b => $"{b.TableCode}.{b.ColumnCode} ({b.OutputCode})"));
                var count = g.Count();

                return new ExpressionDiagnostic(
                    "ECR-CALC-0422",
                    $"Методологія {code} не має жодної опублікованої версії, але активно прив'язана "
                    + $"до колонок цієї версії шаблону ({count}): {sample}. Перерахунок документа "
                    + "відхилятиметься цілком. Опублікуйте методологію або вимкніть прив'язки.",
                    0,
                    1,
                    "err.ECR-CALC-0422.bindingMethodologyNotPublished",
                    new Dictionary<string, string>
                    {
                        ["methodologyCode"] = code,
                        ["bindingCount"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["bindings"] = sample,
                    });
            })];
    }

    /// <summary>
    /// Дві активні прив'язки на одну колонку з однаковим предикатом (<c>ECR-TMPL-0422</c>,
    /// <c>bindingColumnConflict</c>) — одне зауваження на колонку (P2-1).
    /// </summary>
    /// <param name="active">Активні прив'язки колонок цієї версії.</param>
    /// <remarks>
    /// Різні предикати на одній колонці законні (звужують різні рядки) і не чіпаються; зріз
    /// на них детермінований (найбільший <c>Id</c>). Охоплює спадок до появи перевірки на запису.
    ///
    /// ⛔ RC14, приймальна Land: блокується ЛИШЕ коли жодна з конфліктуючих методологій не має
    /// правил вибору (<c>MethodologyRule</c> / <c>MethodologyCategoryRule</c> в її опублікованій
    /// версії, <see cref="ActiveColumnBinding.HasSelectionRules"/>). У Land усі методології аркуша
    /// прив'язані до тих самих колонок з предикатом <c>{}</c>, а ВИБІР методології для рядка робить
    /// рушій за правилами — це законна конфігурація; для неї див.
    /// <see cref="FindRuleSelectedColumnConflicts"/> (попередження в журнал, не відмова).
    /// </remarks>
    public static IReadOnlyList<ExpressionDiagnostic> CheckDuplicateColumnBindings(
        IReadOnlyList<ActiveColumnBinding> active)
    {
        ArgumentNullException.ThrowIfNull(active);

        var result = new List<ExpressionDiagnostic>();
        foreach (var (dup, cluster, ruleSelected) in ConflictClusters(active))
        {
            if (ruleSelected)
            {
                continue;
            }

            var sample = ClusterSample(cluster);

            result.Add(new ExpressionDiagnostic(
                "ECR-TMPL-0422",
                $"Колонка {dup.TableCode}.{dup.ColumnCode} має кілька активних прив'язок з однаковим предикатом: "
                + $"{sample}. Звузьте предикат або вимкніть зайві.",
                0,
                1,
                "err.ECR-TMPL-0422.bindingColumnConflict",
                new Dictionary<string, string>
                {
                    ["columnCode"] = $"{dup.TableCode}.{dup.ColumnCode}",
                    ["outputCode"] = sample,
                }));
        }

        return result;
    }

    /// <summary>
    /// One result of a methodology in two columns of a table with different units: one number is stored for a row, so one of the columns would show a
    /// wrong one. One finding per table and result.
    /// </summary>
    /// <param name="active">Active bindings of the columns of the version.</param>
    public static IReadOnlyList<ExpressionDiagnostic> CheckOutputColumnUnits(IReadOnlyList<ActiveColumnBinding> active)
    {
        ArgumentNullException.ThrowIfNull(active);

        var result = new List<ExpressionDiagnostic>();
        foreach (var group in active
                     .Where(b => b.ColumnUnitId is not null)
                     .GroupBy(b => (b.TableDefId, Methodology: b.MethodologyCode.ToUpperInvariant(), Output: b.OutputCode.ToUpperInvariant())))
        {
            // One column of each unit names the conflict; twelve months in the same unit would only hide it.
            var units = group.DistinctBy(b => b.ColumnUnitId).ToList();
            if (units.Count < 2)
            {
                continue;
            }

            var first = units[0];
            var columns = string.Join(", ", units.Take(UnitConflictSample).Select(b => $"{b.ColumnCode} ({b.ColumnUnitCode})"))
                          + (units.Count > UnitConflictSample ? ", …" : string.Empty);
            result.Add(new ExpressionDiagnostic(
                "ECR-TMPL-0422",
                $"Columns of table {first.TableCode} take output {first.MethodologyCode}.{first.OutputCode} in different units: {columns}. "
                + "One number is stored for a row, so one of them would be wrong.",
                0,
                1,
                "err.ECR-TMPL-0422.bindingUnitConflict",
                new Dictionary<string, string>
                {
                    ["tableCode"] = first.TableCode,
                    ["outputCode"] = $"{first.MethodologyCode}.{first.OutputCode}",
                    ["columns"] = columns,
                }));
        }

        return result;
    }

    /// <summary>How many columns a finding about units names.</summary>
    private const int UnitConflictSample = 5;

    /// <summary>
    /// Конфлікти прив'язок, які НЕ блокують публікацію, бо вибір методології для рядка робиться
    /// правилами (<c>MethodologyRule</c>/<c>MethodologyCategoryRule</c>) — для попередження в журнал.
    /// </summary>
    /// <param name="active">Активні прив'язки колонок цієї версії.</param>
    /// <returns>Рядки «Таблиця.Колонка: методологія.вихід, …»; порожньо — таких немає.</returns>
    /// <remarks>
    /// Правило: група прив'язок однієї колонки з еквівалентним предикатом блокує публікацію, коли
    /// жодна з її методологій не має правил; якщо хоч одна має — лише попередження.
    /// </remarks>
    public static IReadOnlyList<string> FindRuleSelectedColumnConflicts(
        IReadOnlyList<ActiveColumnBinding> active)
    {
        ArgumentNullException.ThrowIfNull(active);

        return [.. ConflictClusters(active)
            .Where(c => c.RuleSelected)
            .Select(c => $"{c.First.TableCode}.{c.First.ColumnCode}: {ClusterSample(c.Cluster)}")];
    }

    /// <summary>
    /// Таблиці, де колонки, прив'язані до місяця (<c>IsMonthColumn</c> + <c>MonthNumber</c>), стоять без групи
    /// заголовків — попередження в журнал, НЕ відмова публікації.
    /// </summary>
    /// <param name="version">Версія, що публікується.</param>
    /// <returns>Рядки «Таблиця: N із M місячних колонок без групи (приклад)»; порожньо — усі в групах.</returns>
    /// <remarks>
    /// ⛔ Land 10.11 (<c>D-474</c>): усі версії LAND_UI публікувалися з НУЛЕМ груп, і 36 колонок T3_00 читалися як
    /// «Running hours / Liquid fuel / Gas» дванадцять разів без слова про місяць — людина бачила це як «місяців немає».
    /// Сітка малює смуги лише з груп заголовків (<c>MonthNumber</c> заголовків не читає). Попередження, а не відмова:
    /// група — презентаційне поле (ФВ-7.2), її додають і на опублікованій версії.
    /// </remarks>
    public static IReadOnlyList<string> FindMonthColumnsWithoutMonthGroup(TemplateVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);

        var result = new List<string>();
        foreach (var table in LiveTables(version.Sheets))
        {
            var groups = table.HeaderGroups.Select(g => g.Id).ToHashSet();
            var month = table.Columns
                .Where(c => !c.IsDeleted && c.IsMonthColumn && c.MonthNumber is not null)
                .OrderBy(c => c.Ordinal).ThenBy(c => c.Code, StringComparer.Ordinal)
                .ToList();
            var bare = month.Where(c => c.HeaderGroupId is not { } id || !groups.Contains(id)).ToList();
            if (bare.Count == 0)
            {
                continue;
            }

            result.Add(
                $"{table.Code}: {bare.Count} із {month.Count} місячних колонок без групи заголовків "
                + $"({string.Join(", ", bare.Take(3).Select(c => c.Code))}{(bare.Count > 3 ? ", …" : string.Empty)})");
        }

        return result;
    }

    /// <summary>
    /// integ-source-doc-reader-generic: calculated rows of month tables that no short formula name fills
    /// (<see cref="MonthColumnCalculatedRows.NotAddressed"/>) - their result would be lost without a word.
    /// </summary>
    /// <param name="version">Version being published.</param>
    /// <returns>Rows by table; empty - every calculated row is addressed.</returns>
    public static IReadOnlyList<NotAddressedRow> FindNotAddressedRows(TemplateVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return
        [
            .. from sheet in version.Sheets
               where !sheet.IsDeleted
               from table in sheet.Tables
               where !table.IsDeleted
               from key in MonthColumnCalculatedRows.NotAddressed(
                   [.. MonthColumnCalculatedRows.TargetsOf(table).Select(r => (r.Key, r.Value))])
               select new NotAddressedRow(sheet.Code, table.Code, key),
        ];
    }

    /// <summary>
    /// A refusal for each table with such rows, except rows that are already so in the published version: their results do not
    /// change, so the template stays publishable.
    /// </summary>
    /// <param name="found">Rows of the version being published.</param>
    /// <param name="published">The same rows of the current published version.</param>
    /// <remarks>
    /// A refusal, not a warning: publish answers without a body, and its warnings go only to the server log, so the author would
    /// not see one.
    /// </remarks>
    public static IReadOnlyList<ExpressionDiagnostic> CheckNotAddressedRows(
        IReadOnlyList<NotAddressedRow> found, IReadOnlyList<NotAddressedRow> published)
        =>
        [
            .. found.Except(published)
                .GroupBy(r => r.TableCode, r => r.RowKey, StringComparer.Ordinal)
                .Select(g => (Table: g.Key, Rows: string.Join(", ", g)))
                .Select(g => new ExpressionDiagnostic(
                    ErrorCodes.TemplateInvalid,
                    $"Table {g.Table}: no short formula name fills the calculated rows {g.Rows}. Set the formula target of each row "
                    + "(the row key itself, if the formulas use the full key).",
                    0,
                    1,
                    "err.ECR-TMPL-0422.calculatedRowNotAddressed",
                    new Dictionary<string, string> { ["tableCode"] = g.Table, ["rows"] = g.Rows })),
        ];

    /// <summary>
    /// D-474: the column has one value for the whole year, so the result of a month does not belong there. Asked by the check below and by
    /// the publication before it connects a column (<see cref="TemplateOutputConnector"/>).
    /// </summary>
    /// <param name="layout">Layout of the version.</param>
    /// <param name="table">Layout of the table.</param>
    /// <param name="isMonthColumn">The column belongs to a month.</param>
    public static bool HasOneValueForYear(TemplateLayout layout, TableLayoutKind table, bool isMonthColumn)
        => layout == TemplateLayout.YearWithMonthColumns
           && (table is TableLayoutKind.MonthsInColumns or TableLayoutKind.PerPeriodInstance)
           && !isMonthColumn;

    /// <summary>
    /// Розкладка «рік, місяці колонками» (<c>D-474</c>) несумісна з розрахунками, що залежать від місяця, у НЕмісячних
    /// колонках: відмова публікації.
    /// </summary>
    /// <param name="version">Версія, що публікується.</param>
    /// <param name="formulaEngine">Рушій формул (розбір виразів).</param>
    /// <param name="active">Активні прив'язки колонок цієї версії до методологій.</param>
    /// <returns>По одній діагностиці на таблицю й вид порушення; порожньо — розкладка сумісна.</returns>
    /// <remarks>
    /// ⛔ У річній розкладці немісячна комірка зберігається ОДИН раз на рік (якір — січень). Формула з
    /// <c>[Period].Days</c> чи методологія в такій колонці дають число одного місяця, показане як річне — Land
    /// (669 розрахованих колонок, усі немісячні) так перемкнути не можна
    /// (<c>docs/build/D474-year-layout-calculated-cells.md</c>, варіант A).
    /// Перевіряються таблиці <see cref="TableLayoutKind.MonthsInColumns"/> і ✎ b14 N1 <see cref="TableLayoutKind.PerPeriodInstance"/>:
    /// у річній розкладці «екземпляр на період» — теж ОДНА копія на рік у якорі (HSE401: <c>[Period].Days</c> = 365 у
    /// річному проєкті й 31 у січні місячного). <c>[Period].Year</c> у межах року стала — дозволена. Посилання на інший період
    /// (<c>[Period:-1]</c> у комірці) не ловиться: перенесення з минулого року законне. Транзитивна залежність
    /// (формула від формули) окремо не шукається: корінь такого ланцюга завжди спіймано тут.
    /// Вираз, що не розбирається, пропускається — його відхиляє <see cref="Run"/>.
    /// </remarks>
    public static IReadOnlyList<ExpressionDiagnostic> CheckYearLayoutPeriodDependence(
        TemplateVersion version,
        IFormulaEngine formulaEngine,
        IReadOnlyList<ActiveColumnBinding> active)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);
        ArgumentNullException.ThrowIfNull(active);

        if (version.Layout != TemplateLayout.YearWithMonthColumns)
        {
            return [];
        }

        var boundColumns = active.Select(b => b.ColumnDefId).ToHashSet();
        var result = new List<ExpressionDiagnostic>();
        foreach (var table in LiveTables(version.Sheets).Where(t => t.LayoutKind is TableLayoutKind.MonthsInColumns or TableLayoutKind.PerPeriodInstance))
        {
            var columns = table.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Id);

            var formulaColumns = new SortedSet<string>(StringComparer.Ordinal);
            var formulaCount = 0;
            foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
            {
                ColumnDef? target = null;
                if (formula.ColumnDefId is { } columnId && columns.TryGetValue(columnId, out target) && target.IsMonthColumn)
                {
                    continue;
                }

                var root = formulaEngine.Parse(formula.Expression, formula.Dialect).Expression?.Root;
                if (root is null || !DependsOnMonth(root))
                {
                    continue;
                }

                formulaCount++;
                if (target is not null)
                {
                    formulaColumns.Add(target.Code);
                }
            }

            if (formulaCount > 0)
            {
                var sample = Sample(formulaColumns);
                result.Add(new ExpressionDiagnostic(
                    "ECR-TMPL-0422",
                    $"Розкладка «рік, місяці колонками»: у таблиці {table.Code} {formulaCount} формул немісячних колонок "
                    + $"залежать від місяця ([Period]): {sample}. Залиште розкладку «копія на місяць» або перенесіть "
                    + "розрахунок у місячні колонки.",
                    0,
                    1,
                    "err.ECR-TMPL-0422.yearLayoutPeriodFormula",
                    new Dictionary<string, string>
                    {
                        ["tableCode"] = table.Code,
                        ["count"] = formulaCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["columns"] = sample,
                    }));
            }

            var bound = columns.Values
                .Where(c => boundColumns.Contains(c.Id) && HasOneValueForYear(version.Layout, table.LayoutKind, c.IsMonthColumn))
                .Select(c => c.Code)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToList();
            if (bound.Count > 0)
            {
                var sample = Sample(bound);
                result.Add(new ExpressionDiagnostic(
                    "ECR-TMPL-0422",
                    $"Розкладка «рік, місяці колонками»: у таблиці {table.Code} {bound.Count} немісячних колонок "
                    + $"прив'язано до методологій: {sample}. Результат методології — місячний; залиште розкладку "
                    + "«копія на місяць» або прив'яжіть методологію до місячних колонок.",
                    0,
                    1,
                    "err.ECR-TMPL-0422.yearLayoutNonMonthBinding",
                    new Dictionary<string, string>
                    {
                        ["tableCode"] = table.Code,
                        ["count"] = bound.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["columns"] = sample,
                    }));
            }
        }

        return result;

        static string Sample(IReadOnlyCollection<string> codes)
            => codes.Count == 0
                ? "—"
                : string.Join(", ", codes.Take(3)) + (codes.Count > 3 ? ", …" : string.Empty);
    }

    /// <summary>F250: the version has columns of single months and a project on it has periods that are neither months nor a year.</summary>
    /// <param name="projectCode">Code of the project; <c>null</c> - the person may see none of them, so it is not named.</param>
    public static ExpressionDiagnostic ProjectWithoutMonths(string? projectCode)
        => new(
            "ECR-TMPL-0422",
            $"The version has columns for single months; the periods of the project {projectCode} that uses it are longer than a month.",
            0,
            1,
            projectCode is null ? "err.ECR-TMPL-0422.projectWithoutMonthsUnnamed" : "err.ECR-TMPL-0422.projectWithoutMonths",
            projectCode is null ? null : new Dictionary<string, string> { ["projectCode"] = projectCode });

    /// <summary>
    /// ✎ LAND-YEAR L0a: псевдоніми місячних входів методологій (<c>cfg.MonthInputAlias</c>) — відмова публікації
    /// (<c>ECR-TMPL-0422</c>, <c>monthInputAliasInvalid</c>), одна діагностика на таблицю.
    /// </summary>
    /// <param name="version">Версія, що публікується.</param>
    /// <param name="aliases">Псевдоніми таблиць цієї версії.</param>
    /// <returns>По одній діагностиці на таблицю з хибними псевдонімами; порожньо — усі коректні.</returns>
    /// <remarks>
    /// ⛔ Псевдонім мовчки годує методологію чужим місяцем, якщо він хибний (ризик 5 плану LAND-YEAR), тому правила
    /// перевіряються до публікації, а не під час прогону:
    /// <list type="bullet">
    /// <item>версія — <see cref="TemplateLayout.YearWithMonthColumns"/>, таблиця — жива й <see cref="TableLayoutKind.MonthsInColumns"/>;</item>
    /// <item>ціль — жива МІСЯЧНА колонка ТІЄЇ САМОЇ таблиці з <c>MonthNumber</c> = місяцю псевдоніма;</item>
    /// <item>ім'я псевдоніма не збігається з кодом жодної живої колонки таблиці (інакше аргумент <c>@Код</c> мав би два
    /// значення).</item>
    /// </list>
    /// </remarks>
    public static IReadOnlyList<ExpressionDiagnostic> CheckMonthInputAliases(
        TemplateVersion version, IReadOnlyList<MonthInputAlias> aliases)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(aliases);

        if (aliases.Count == 0)
        {
            return [];
        }

        var yearLayout = version.Layout == TemplateLayout.YearWithMonthColumns;
        var tables = LiveTables(version.Sheets).ToDictionary(t => t.Id);
        var result = new List<ExpressionDiagnostic>();
        foreach (var group in aliases.GroupBy(a => a.TableDefId).OrderBy(g => g.Key))
        {
            tables.TryGetValue(group.Key, out var table);
            var columns = table?.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Id) ?? [];
            var codes = columns.Values.Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tableOk = yearLayout && table is { LayoutKind: TableLayoutKind.MonthsInColumns };

            var bad = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var alias in group)
            {
                var valid = tableOk
                    && columns.TryGetValue(alias.ColumnDefId, out var target)
                    && target.IsMonthColumn
                    && target.MonthNumber == alias.MonthNumber
                    && !codes.Contains(alias.Alias);
                if (!valid)
                {
                    bad.Add(string.Create(
                        System.Globalization.CultureInfo.InvariantCulture, $"{alias.Alias}@M{alias.MonthNumber:00}"));
                }
            }

            if (bad.Count == 0)
            {
                continue;
            }

            var tableCode = table?.Code ?? group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var sample = string.Join(", ", bad.Take(3)) + (bad.Count > 3 ? ", …" : string.Empty);
            result.Add(new ExpressionDiagnostic(
                "ECR-TMPL-0422",
                $"Псевдоніми місячних входів методологій у таблиці {tableCode} некоректні — {bad.Count}: {sample}. "
                + "Ціль псевдоніма — місячна колонка тієї самої таблиці з тим самим місяцем, ім'я не збігається з кодом "
                + "колонки, версія — «рік, місяці колонками», таблиця — «місяці в колонках».",
                0,
                1,
                "err.ECR-TMPL-0422.monthInputAliasInvalid",
                new Dictionary<string, string>
                {
                    ["tableCode"] = tableCode,
                    ["count"] = bad.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["aliases"] = sample,
                }));
        }

        return result;
    }

    /// <summary>Чи читає вираз властивість періоду, що змінюється від місяця до місяця (усе, крім <c>Year</c>).</summary>
    private static bool DependsOnMonth(AstNode root)
    {
        var pending = new Stack<AstNode>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            switch (node)
            {
                case PeriodPropertyNode period:
                    if (!string.Equals(period.Property, "YEAR", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    break;
                case UnaryNode unary:
                    pending.Push(unary.Operand);
                    break;
                case BinaryNode binary:
                    pending.Push(binary.Left);
                    pending.Push(binary.Right);
                    break;
                case ConditionalNode conditional:
                    pending.Push(conditional.Condition);
                    pending.Push(conditional.WhenTrue);
                    pending.Push(conditional.WhenFalse);
                    break;
                case FunctionNode function:
                    foreach (var argument in function.Arguments)
                    {
                        pending.Push(argument);
                    }

                    break;
                case CellReferenceNode { Row: RowSelector.Predicate predicate }:
                    pending.Push(predicate.Condition);
                    break;
                default:
                    break;
            }
        }

        return false;
    }

    private static string ClusterSample(List<ActiveColumnBinding> cluster)
        => string.Join(", ", cluster.Take(5).Select(b => $"{b.MethodologyCode}.{b.OutputCode}"))
            + (cluster.Count > 5 ? ", …" : string.Empty);

    /// <summary>Кластери прив'язок однієї колонки з еквівалентним предикатом (розміром ≥ 2).</summary>
    private static IEnumerable<(ActiveColumnBinding First, List<ActiveColumnBinding> Cluster, bool RuleSelected)>
        ConflictClusters(IReadOnlyList<ActiveColumnBinding> active)
    {
        foreach (var group in active.GroupBy(b => b.ColumnDefId).OrderBy(g => g.Key))
        {
            var list = group.ToList();
            var seen = new HashSet<ActiveColumnBinding>(ReferenceEqualityComparer.Instance);
            foreach (var first in list)
            {
                if (seen.Contains(first))
                {
                    continue;
                }

                var cluster = list.Where(b => ReferenceEquals(b, first)
                    || BindingPredicate.AreEquivalent(first.MatchJson, b.MatchJson)).ToList();
                foreach (var member in cluster)
                {
                    seen.Add(member);
                }

                if (cluster.Count > 1)
                {
                    yield return (first, cluster, cluster.Any(b => b.HasSelectionRules));
                }
            }
        }
    }

    /// <summary>
    /// Обчислювані колонки без джерела значення (<c>ECR-TMPL-4226</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Виявлено живим прогоном: версія з колонкою типу <c>Calculated</c>, до
    /// якої не прив'язано НІЧОГО, публікувалася без жодного зауваження. Тип
    /// колонки обіцяє «значення рахує система» і тим самим забороняє ручний
    /// ввід (<c>EditDenyReason.CalculatedCell</c>) — тож оператор отримує
    /// порожню клітинку, якої не має права заповнити, і жодного пояснення.
    /// Перерахунок для неї теж не робить нічого: ні формули в графі
    /// (<c>cfg.FormulaDependency</c>), ні прив'язки в
    /// <c>RecalculationJob.BindingsAsync</c>. Дефект мовчазний рівно того
    /// ґатунку, від якого вся ця перевірка й існує: помилка, видима лише як
    /// порожнє місце у звіті.
    ///
    /// ⚠ Джерел ДВА, і обидва рівноправні: формула шаблону
    /// (<c>CellDataType.Formula</c>) і вихід методології
    /// (<c>CellDataType.Calculated</c> → <c>cfg.CalculationBinding</c>).
    /// Вимагати «формулу» від колонки типу <c>Calculated</c> означало б
    /// відхиляти нормальну конфігурацію: методологія пише в неї за посиланням і
    /// формули шаблону не має за побудовою (<c>D-69</c>). Тому перевіряється
    /// НАЯВНІСТЬ хоч якогось джерела, а не конкретний його вид.
    ///
    /// ⚠ Перевірка стоїть на ПУБЛІКАЦІЇ, а не на збереженні колонки. Порядок
    /// роботи конфігуратора зворотний до порядку залежності: спершу заводять
    /// колонку, і лише потім прив'язують до неї вихід методології (адреса
    /// прив'язки — сам <c>ColumnDefId</c>, <c>UQ_CalculationBinding</c>).
    /// Заборона на збереженні зробила б цей порядок неможливим.
    /// </remarks>
    private static void CheckComputedColumns(
        TableDef table, IReadOnlySet<int>? boundColumnIds, List<ExpressionDiagnostic> diagnostics)
    {
        var computed = Recalculation.FormulaOutputs.SourcedColumnsOf(table);

        // ⛔ ЛИШЕ `Formula`, а НЕ будь-яка обчислювана (`IsComputed`). Спершу
        // тут стояло `IsComputed`, і це виявилося занадто суворо: воно
        // забороняло публікувати структуру, доки кожна `Calculated`-колонка вже
        // має прив'язку. Але джерело `Calculated`-колонки живе ПОЗА версією
        // шаблону (`cfg.CalculationBinding`), і заводить його ІНША людина —
        // методолог, — уже після того, як структуру опубліковано: методологію
        // немає до чого прив'язувати, доки немає опублікованого шаблону.
        //
        // ⚠ Знайдено не міркуванням, а падінням:
        // `CalculationOrchestratorConcurrencyScenarios` заводить дві
        // `Calculated`-колонки, публікує версію й лише потім створює дві
        // методології та прив'язує їх. Це не хиба сценарію — це штатний
        // порядок ролей, і перевірка його забороняла.
        //
        // ⚠ Для `Formula` вимога лишається жорсткою, і саме тому вона чесна:
        // формула колонки живе В ЦІЙ САМІЙ ВЕРСІЇ, тож у момент публікації
        // відомо остаточно — вона є або її немає, і «з'явиться пізніше» тут не
        // буває.
        //
        // ⚠ Ціна звуження названа: `Calculated`-колонка без прив'язки
        // публікується й далі, і в опублікованій формі це порожня клітинка,
        // яку оператор не має права заповнити. Ловити це має інша перевірка —
        // не на публікації структури, а там, де вже видно обидві половини
        // конфігурації.
        //
        // ⚠ Ця перевірка ТЕПЕР Є, і вона не гейт:
        // `ConsistencyCheckJob.UnboundCalculatedColumnsAsync` (знахідка
        // `UNBOUND_CALCULATED_COLUMN` в `aud.ConsistencyIssue`). Гейтом вона
        // бути не може за побудовою — «`Calculated` без прив'язки» є законним
        // перехідним станом на КОЖНОМУ переході життєвого циклу (публікація
        // методології, активація проєкту, створення документа), і доказ цього
        // — наявні сценарії, які саме так і роблять. Обґрунтування повністю —
        // у remarks того методу.
        foreach (var column in table.Columns.Where(c =>
            !c.IsDeleted && c.DataType == Domain.Enums.CellDataType.Formula))
        {
            if (computed.Contains(column.Id) || boundColumnIds?.Contains(column.Id) == true)
            {
                continue;
            }

            // Названо КОНКРЕТНУ колонку: «є помилки» змусило б конфігуратора
            // шукати винуватця серед сотень колонок руками.
            diagnostics.Add(new ExpressionDiagnostic(
                ExpressionErrors.CalculatedWithoutSource,
                $"Колонка {table.Code}.{column.Code} має тип {column.DataType}, тобто мусить "
                + "рахуватися формулою шаблону — а формули в цій версії немає. В опублікованій "
                + "формі це порожня клітинка, яку оператор не має права заповнити, і яку ніщо "
                + "не заповнить за нього.",
                0,
                1,
                "err.ECR-TMPL-4226.calculatedWithoutSource",
                new Dictionary<string, string>
                {
                    ["tableCode"] = table.Code,
                    ["columnCode"] = column.Code,
                    ["dataType"] = column.DataType.ToString(),
                }));
        }
    }

    /// <summary>
    /// Фіксована таблиця без жодного живого <c>RowDef</c> (<c>ECR-TMPL-4228</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Знайдено живим переглядом стенду: шаблон версії 1, 92 таблиці, 0
    /// <c>RowDef</c> — нові документи з такого шаблону створювалися без
    /// жодного рядка у фіксованих таблицях: порожні, непридатні для введення
    /// даних, і користувач не розуміє чому. Публікація такого не бачила
    /// взагалі — `Run` дивиться лише на формули, а формул тут і не було, бо
    /// формулі в такій таблиці нема на який рядок писатися.
    ///
    /// ⚠ Лише <c>RowMode.Fixed</c>. <c>Mixed</c> навмисно НЕ звужує список:
    /// там рядки може додати користувач (<c>TableDef.AllowsDynamicRows</c>),
    /// тож нуль рядків на момент публікації — законний стартовий стан, а не
    /// дефект. Звузити перевірку до самого лише <c>Fixed</c> — свідоме
    /// рішення, а не недогляд: тільки <c>Fixed</c> обіцяє «рядки визначені в
    /// шаблоні» й не має ІНШОГО шляху їх отримати — після публікації рядок
    /// зафіксованій таблиці вже нізвідки взяти.
    ///
    /// ⚠ <c>!IsDeleted</c>, а не просто «Rows.Count == 0»: таблиця, у якої всі
    /// рядки м'яко видалені, для оператора виглядає так само порожньою, як і
    /// таблиця, де рядків не заводили ніколи.
    /// </remarks>
    private static void CheckHeaderGroups(TableDef table, List<ExpressionDiagnostic> diagnostics)
    {
        if (table.HeaderGroups.Count == 0)
        {
            return;
        }

        var byId = table.HeaderGroups.ToDictionary(g => g.Id, g => g.Code);
        var nodes = table.HeaderGroups
            .Select(g => new Domain.Services.HeaderGroupNode(
                g.Code, g.ParentGroupId is { } p && byId.TryGetValue(p, out var pc) ? pc : null))
            .ToList();
        var placements = table.Columns.Where(c => !c.IsDeleted)
            .Select(c => new Domain.Services.HeaderColumnPlacement(
                c.Code, c.Ordinal, c.HeaderGroupId is { } id ? (byId.TryGetValue(id, out var gc) ? gc : $"#{id}") : null))
            .ToList();

        foreach (var violation in Domain.Services.ColumnHeaderGroupRules.Validate(table.Code, nodes, placements))
        {
            diagnostics.Add(new ExpressionDiagnostic(
                ErrorCodes.HeaderGroupInvalid, violation.Message, 0, 1, violation.MessageKey, violation.Args.ToDictionary(a => a.Key, a => a.Value)));
        }
    }

    private static void CheckFixedTableRows(TableDef table, List<ExpressionDiagnostic> diagnostics)
    {
        if (table.RowMode != TableRowMode.Fixed)
        {
            return;
        }

        if (table.Rows.Any(r => !r.IsDeleted))
        {
            return;
        }

        diagnostics.Add(new ExpressionDiagnostic(
            ErrorCodes.FixedTableWithoutRows,
            $"Таблиця {table.Code} фіксована (рядки визначені в шаблоні), але жодного рядка в "
            + "ній немає. В опублікованій формі це порожня таблиця, у яку оператор не зможе "
            + "ввести жодного значення.",
            0,
            1,
            "err.ECR-TMPL-4228.fixedTableWithoutRows",
            new Dictionary<string, string> { ["tableCode"] = table.Code }));
    }

    /// <summary>
    /// Правила з перетинними областями дії і різними рівнями (<c>ФВ-5.10</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Область дії — це пара «рівень області × колонка», а не сам предикат:
    /// чи перетинаються УМОВИ двох правил, статично не з'ясувати. Але дві дії
    /// на ту саму комірку з різними рівнями — суперечність незалежно від
    /// умов: комірковий <c>Error</c> блокує запис, а <c>Warning</c> ні, і
    /// оператор бачить пораду, якої не може виконати.
    ///
    /// ⚠ Правило без <c>ColumnDefId</c> накриває ВСІ колонки таблиці, тому
    /// перетинається з кожним правилом тієї ж області.
    /// </remarks>
    private static void CheckSeverityConflicts(TableDef table, List<ExpressionDiagnostic> diagnostics)
    {
        var active = table.ValidationRules.Where(r => r.IsActive).ToList();

        foreach (var scope in active.Select(r => r.Scope).Distinct())
        {
            var inScope = active.Where(r => r.Scope == scope).ToList();

            foreach (var rule in inScope)
            {
                foreach (var other in inScope)
                {
                    // Пара розглядається один раз і лише в один бік: інакше
                    // кожна суперечність приїхала б до користувача двічі.
                    if (string.CompareOrdinal(rule.Code, other.Code) >= 0)
                    {
                        continue;
                    }

                    if (rule.Severity == other.Severity || !Overlap(rule, other))
                    {
                        continue;
                    }

                    diagnostics.Add(new ExpressionDiagnostic(
                        ExpressionErrors.RuleConflict,
                        $"Правила {rule.Code} ({rule.Severity}) і {other.Code} ({other.Severity}) "
                        + $"діють на ту саму область таблиці {table.Code} з різними рівнями.",
                        0,
                        1,
                        "err.ECR-TMPL-4224.severityConflict",
                        new Dictionary<string, string>
                        {
                            ["tableCode"] = table.Code,
                            ["ruleCode"] = rule.Code,
                            ["severity"] = rule.Severity.ToString(),
                            ["otherRuleCode"] = other.Code,
                            ["otherSeverity"] = other.Severity.ToString(),
                        }));
                }
            }
        }
    }

    /// <summary>Чи накривають два правила спільну колонку.</summary>
    private static bool Overlap(ValidationRule left, ValidationRule right)
        => left.ColumnDefId is null || right.ColumnDefId is null
           || left.ColumnDefId == right.ColumnDefId;

    /// <summary>
    /// Обов'язкові колонки без правила і без формули (<c>ФВ-5.11</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Структурна перевірка обов'язковості спрацьовує НА ЗАПИСІ: явна
    /// порожнеча в обов'язковій колонці відхиляється. Комірку, якої не
    /// торкалися взагалі, вона не бачить — записи не було. Тому «обов'язкова»
    /// без жодного правила рівня рядка, таблиці чи документа — це обіцянка
    /// без виконавця: подання пройде з незаповненим полем.
    ///
    /// ⚠ Обчислювана колонка покриття не потребує: значення в ній з'являється
    /// саме, і «не заповнено» для неї означало б помилку розрахунку.
    /// </remarks>
    private static void CheckRequiredCoverage(TableDef table, List<ExpressionDiagnostic> diagnostics)
    {
        var covered = table.ValidationRules
            .Where(r => r.IsActive)
            .Select(r => r.ColumnDefId)
            .ToHashSet();

        // Правило без колонки накриває таблицю цілком.
        var coversEverything = covered.Contains(null);

        // ⛔ D1: колонку заповнює ЛИШЕ формула області Column. Комірочна (Cell) формула має
        // ColumnDefId свого стовпця, але рахує одну комірку: раніше одна така формула знімала
        // 4225 для ВСІЄЇ колонки, і решта її комірок лишалися обов'язковими без виконавця.
        var computed = table.Formulas
            .Where(f => !f.IsDeleted && f.Scope == Domain.Enums.FormulaScope.Column)
            .Select(f => f.ColumnDefId)
            .ToHashSet();

        foreach (var column in table.Columns.Where(c => !c.IsDeleted && c.IsRequired))
        {
            if (coversEverything || covered.Contains(column.Id) || computed.Contains(column.Id))
            {
                continue;
            }

            diagnostics.Add(new ExpressionDiagnostic(
                ExpressionErrors.RequiredNotCovered,
                $"Колонка {table.Code}.{column.Code} обов'язкова, але її не перевіряє жодне "
                + "правило і не заповнює жодна формула: незаповнене значення не буде помічене.",
                0,
                1,
                "err.ECR-TMPL-4225.requiredNotCovered",
                new Dictionary<string, string>
                {
                    ["tableCode"] = table.Code,
                    ["columnCode"] = column.Code,
                }));
        }
    }
}

/// <summary>
/// Місце виразу в структурі версії.
/// </summary>
/// <remarks>
/// ⚠ Усі три поля необов'язкові, і це не послаблення. Редактор виразів
/// відкривають і тоді, коли формула ще нікуди не прив'язана: людина пише текст
/// і лише потім вирішує, чиєю колонкою він буде. Вимагати місце наперед
/// означало б, що перевірити вираз можна лише після того, як його вже кудись
/// поклали.
/// </remarks>
/// <param name="TableDefId">Таблиця, в якій живе вираз; <c>null</c> — ще ніде.</param>
/// <param name="RowKey">Рядок формули; <c>null</c> для формул рівня колонки.</param>
/// <param name="ColumnDefId">Колонка — для підстановки <c>{Month}</c>.</param>
public readonly record struct ExpressionSite(int? TableDefId, string? RowKey, int? ColumnDefId);

/// <summary>
/// Оточення перевірки виразу: що саме можна перевірити в цьому виклику.
/// </summary>
/// <remarks>
/// ⛔ Кожне поле, яке дорівнює <c>null</c>, ВИМИКАЄ свою групу перевірок, і
/// перелік зауважень стає рівно настільки повним, наскільки повне оточення.
/// Це названо явно, бо порожній перелік без структури означає «синтаксис
/// цілий», а не «вираз правильний», — і сплутати ці два твердження означає
/// пообіцяти публікацію, якої не буде.
/// </remarks>
/// <param name="FormulaEngine">Розбір виразу і обхід AST; потрібен завжди.</param>
/// <param name="Structure">
/// Знімок структури версії; <c>null</c> — посилання не перевіряються.
/// </param>
/// <param name="TypeContext">Джерело типів; <c>null</c> — типи не перевіряються.</param>
/// <param name="UnitContext">Джерело одиниць; <c>null</c> — одиниці не перевіряються.</param>
public sealed record ExpressionScope(
    IFormulaEngine FormulaEngine,
    TemplateVersionSnapshot? Structure,
    ITypeContext? TypeContext,
    IUnitContext? UnitContext)
{
    private MethodologyResultReads? _resultReads;

    /// <summary>The expression is a rule of validation: it may read a methodology's results, a formula may not.</summary>
    public bool IsRule { get; init; }

    /// <summary>Formulas of rows and cells that <see cref="Structure"/> does not hold: an import has them in the package.</summary>
    public IReadOnlySet<(int TableDefId, string RowKey, int? ColumnDefId)>? OwnFormulas { get; init; }

    /// <summary>The check of reads of results; one for all expressions of the scope.</summary>
    /// <param name="structure">Structure of the version (<see cref="Structure"/>).</param>
    internal MethodologyResultReads ResultReads(TemplateVersionSnapshot structure)
        => _resultReads ??= new MethodologyResultReads(structure, OwnFormulas);
}

/// <summary>Результат перевірки одного виразу.</summary>
/// <param name="Expression">Розібраний вираз із типом результату.</param>
/// <param name="Dependencies">Комірки, від яких вираз залежить.</param>
public sealed record ExpressionCheckResult(
    ParsedExpression Expression,
    IReadOnlyList<FormulaDependencyRef> Dependencies);

/// <summary>A calculated row that no short formula name fills.</summary>
/// <param name="SheetCode">Sheet.</param>
/// <param name="TableCode">Table.</param>
/// <param name="RowKey">Row key.</param>
public sealed record NotAddressedRow(string SheetCode, string TableCode, string RowKey);
