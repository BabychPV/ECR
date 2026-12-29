using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Validation;

/// <summary>
/// Виконує правила валідації. Рівні розрізняються не за суворістю тексту, а
/// за тим, що вони блокують (R-B3): комірковий <c>Error</c> блокує запис,
/// решта — лише подання.
/// </summary>
public sealed class ValidationEngine(IFormulaEngine formulaEngine)
{
    /// <summary>Код, під яким повідомляється про несправне правило.</summary>
    /// <remarks>
    /// ⚠ Не збігається з кодом жодного правила навмисно: це повідомлення про
    /// КОНФІГУРАЦІЮ, а не про дані, і плутати їх не можна.
    /// </remarks>
    public const string BrokenRuleCode = "ECR-VAL-RULE";

    /// <summary>Розібрані вирази правил — один розбір на вираз на екземпляр (scoped = запит).</summary>
    /// <remarks>
    /// ⛔ P-5 (аудит 2026-11-10): доти кожне застосування правила (кожен рядок «Перевірити»/подання, кожна комірка
    /// PATCH) розбирало вираз наново. Ключ — сам текст: діалект тут завжди `Template`. Результат із помилкою теж
    /// кешується (той самий `ECR-VAL-RULE` на кожному застосуванні). Екземпляр scoped і не ділиться між потоками;
    /// AST — незмінні записи, обчислювач їх не змінює.
    /// </remarks>
    private readonly Dictionary<string, Ecr.Expressions.Parsing.ParseResult> _parsed = new(StringComparer.Ordinal);

    private Ecr.Expressions.Parsing.ParseResult ParseRule(string expression)
    {
        if (!_parsed.TryGetValue(expression, out var result))
        {
            result = formulaEngine.Parse(expression, ExpressionDialect.Template);
            _parsed[expression] = result;
        }

        return result;
    }

    /// <summary>Перевіряє одну комірку — виконується синхронно на шляху запису.</summary>
    /// <param name="column">Колонка, до якої належить значення.</param>
    /// <param name="value">Значення комірки.</param>
    /// <param name="rules">Правила таблиці; беруться лише з <c>Scope = 0</c>.</param>
    /// <param name="headers">
    /// Значення шапки документа, ключовані кодом поля — для <c>HDR.X</c> у
    /// виразі правила; порожній словник — прогін без шапки.
    /// </param>
    /// <param name="language">
    /// Мова запиту (<c>en</c>/<c>ru</c>/<c>kz</c>) — <c>ValidationMessage.Message</c>
    /// їде клієнту НАПРЯМУ, без проходу крізь резолвер <c>messageKey</c>
    /// (B-11, UX-аудит, четвертий раунд): ці повідомлення несуть готовий
    /// текст УЖЕ, і клієнт показує його як є.
    /// </param>
    /// <param name="registryFields">
    /// Знімок полів довідника для <c>REGFIELD</c> у правилі (D16-04) — будує
    /// <see cref="TableValidation.LoadRegistryFieldsAsync"/>; <c>null</c> —
    /// порожній знімок, <c>REGFIELD</c> дасть <c>#REF</c>.
    /// </param>
    /// <param name="manualOverride">✎ D-461: значення — ручне значення замість формули (<c>ColumnDef.ValidateManualOverride</c>).</param>
    public IReadOnlyList<ValidationMessage> ValidateCell(
        ColumnDef column, Domain.ValueObjects.CellValueData value, IReadOnlyList<ValidationRule> rules,
        IReadOnlyDictionary<string, ExpressionValue> headers, string language,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, ExpressionValue>>? registryFields = null,
        bool manualOverride = false)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(headers);

        // ⚠ М'який запасний варіант, а не ArgumentException: на відміну від
        // решти конвеєра (де мову несе HTTP-запит і вона гарантовано непорожня,
        // ICurrentUser.CurrentUser.Language), тут викликач — код запису
        // комірки, і порожня мова НЕ має права заблокувати збереження даних.
        // Той самий fallback, що вже дає LocalizedText.Get(language, "en").
        language = string.IsNullOrWhiteSpace(language) ? "en" : language;

        var messages = new List<ValidationMessage>();

        // Спершу СТРУКТУРНА перевірка: тип, обов'язковість, довідник, одиниця.
        // Вона не залежить від конфігурації правил і тому не може «зламатися».
        // ✎ D-461: ручне значення замість формули — та сама перевірка значення, лише без «обчислювана не приймає запису».
        if ((manualOverride ? column.ValidateManualOverride(value) : column.ValidateValue(value)) is { } structural)
        {
            var (text, key, parameters) = StructuralMessage(column, value, structural, language);
            messages.Add(new ValidationMessage(
                ValidationSeverity.Error, "ECR-CELL-0422", text,
                column.TableDefId, null, column.Code, BlocksSave: true, MessageKey: key, Params: parameters));
        }

        foreach (var rule in rules.Where(r => r.IsActive && r.Scope == 0))
        {
            if (rule.ColumnDefId is { } columnId && columnId != column.Id)
            {
                continue;
            }

            // A2-02: коміркове правило бачить лише СВОЮ колонку — Null від решти
            // означає «не обчислено тут», а не зламане правило.
            Evaluate(rule, CellContext(column, value, headers, registryFields), column.TableDefId, null, column.Code, language, messages,
                partialContext: true);
        }

        // ⚠ Повертаються ВСІ порушення, а не перше: користувач має побачити
        // список того, що виправити, а не отримувати їх по одному.
        return messages;
    }

    /// <summary>Перевіряє рядок, таблицю або документ — не блокує запис.</summary>
    /// <param name="scope">Рівень правил: 1 рядок, 2 таблиця, 3 документ.</param>
    /// <param name="rules">Правила таблиці.</param>
    /// <param name="context">Джерело значень для виразів правил.</param>
    /// <param name="headers">
    /// Значення шапки документа, ключовані кодом поля — для <c>HDR.X</c> у
    /// виразі правила; порожній словник — прогін без шапки.
    /// </param>
    /// <param name="language">Мова запиту (B-11) — див. <see cref="ValidateCell"/>.</param>
    /// <param name="registryFields">Знімок довідника для <c>REGFIELD</c> — див. <see cref="ValidateCell"/>.</param>
    /// <param name="partialContext">
    /// A2-02: <c>true</c> — контекст бачить НЕ всі значення (шлях <c>PATCH</c>: лише
    /// надіслані комірки), тож результат <c>Null</c> означає «правило тут не
    /// обчислено» і Warning <c>ECR-VAL-RULE</c> не дає. «Перевірити»/подання
    /// читають повний зріз і лишають <c>false</c> — їхній результат не змінюється.
    /// </param>
    public IReadOnlyList<ValidationMessage> ValidateScope(
        byte scope, IReadOnlyList<ValidationRule> rules, IValidationContext context,
        IReadOnlyDictionary<string, ExpressionValue> headers, string language,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, ExpressionValue>>? registryFields = null,
        bool partialContext = false)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(headers);

        language = string.IsNullOrWhiteSpace(language) ? "en" : language;

        var messages = new List<ValidationMessage>();

        foreach (var rule in rules.Where(r => r.IsActive && r.Scope == scope))
        {
            Evaluate(rule, new ScopeContext(context, registryFields) { Headers = headers }, rule.TableDefId, null, null, language, messages,
                partialContext);
        }

        return messages;
    }

    /// <summary>F334: the cells of its own table a rule reads, to tell the month that answers for it.</summary>
    /// <param name="rule">Rule of the table.</param>
    /// <param name="table">Table with its columns and rows.</param>
    /// <param name="snapshot">Template version of the table.</param>
    /// <returns>
    /// The columns, each with the row the rule names (<c>null</c> - the row it is checked in); <c>null</c> - not all reads are known (the rule
    /// is broken, picks rows by a condition, or names another table or period), so no month may leave it to another one.
    /// </returns>
    public IReadOnlyList<(ColumnDef Column, string? RowKey)>? CellReads(
        ValidationRule rule, TableDef table, Domain.Entities.Configuration.TemplateVersionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(snapshot);

        var parsed = ParseRule(rule.Expression);
        return parsed is { IsSuccess: true, Expression: { } expression } ? CellReads(expression.Root, rule, table, snapshot) : null;
    }

    /// <summary>The same for a rule that is parsed already.</summary>
    /// <param name="root">The rule, parsed.</param>
    /// <param name="rule">Rule of the table.</param>
    /// <param name="table">Table with its columns and rows.</param>
    /// <param name="snapshot">Template version of the table.</param>
    internal static IReadOnlyList<(ColumnDef Column, string? RowKey)>? CellReads(
        Ecr.Expressions.Ast.AstNode root, ValidationRule rule, TableDef table, Domain.Entities.Configuration.TemplateVersionSnapshot snapshot)
    {
        var unresolved = new List<Ecr.Expressions.Parsing.ExpressionDiagnostic>();
        var reads = new Ecr.Expressions.Binding.DependencyExtractor(
                new Ecr.Expressions.Binding.ReferenceResolver(snapshot), new Ecr.Expressions.Binding.RangeExpander())
            .Extract(
                root, table.Id, currentRowKey: null, new Dictionary<int, TableDef> { [table.Id] = table }, unresolved,
                rule.ColumnDefId);
        if (unresolved.Count > 0)
        {
            return null;
        }

        var cells = new List<(ColumnDef Column, string? RowKey)>();
        foreach (var read in reads)
        {
            // A field of a registry entry comes with a read of its lookup cell; the header is one for all months.
            if (read.DependsOnKind is Ecr.Expressions.Binding.DependencyExtractor.KindRegistry
                or Ecr.Expressions.Binding.DependencyExtractor.KindHeader)
            {
                continue;
            }

            if (read.DependsOnKind != Ecr.Expressions.Binding.DependencyExtractor.KindCell
                || read.TableDefId != table.Id
                || read.FilterJson is not null
                || table.Columns.FirstOrDefault(c => c.Id == read.ColumnDefId) is not { } column)
            {
                return null;
            }

            cells.Add((column, read.RowKey));
        }

        return cells;
    }

    /// <summary>F335: whether an active rule reads what a methodology fills, or may: not all of its reads are known (a row named in a table where people add rows). A broken rule reads nothing.</summary>
    /// <param name="rule">Rule of the table.</param>
    /// <param name="table">Table of the rule.</param>
    /// <param name="results">Results of the template version.</param>
    /// <param name="snapshot">Template version of the table.</param>
    internal bool ReadsResult(
        ValidationRule rule, TableDef table, Templates.MethodologyResultReads results,
        Domain.Entities.Configuration.TemplateVersionSnapshot snapshot)
        => NamesResult(rule, table, results)
           || (rule.IsActive && ParseRule(rule.Expression).IsSuccess && CellReads(rule, table, snapshot) is null);

    /// <summary>F335: whether an active rule names a column or a row that a methodology fills.</summary>
    /// <param name="rule">Rule of the table.</param>
    /// <param name="table">Table of the rule.</param>
    /// <param name="results">Results of the template version.</param>
    internal bool NamesResult(ValidationRule rule, TableDef table, Templates.MethodologyResultReads results)
        => rule.IsActive
           && ParseRule(rule.Expression) is { IsSuccess: true, Expression: { } parsed }
           && results.FindForRule(parsed.Root, table.Id, rule.ColumnDefId).Count > 0;

    /// <summary>
    /// Які поля довідника читають правила таблиці через <c>REGFIELD</c>:
    /// пари (Lookup-колонка, код поля).
    /// </summary>
    /// <param name="table">Таблиця з правилами.</param>
    /// <param name="snapshot">Версія шаблону — для резолвінгу посилань.</param>
    /// <remarks>
    /// ⚠ Видобування — СПРАВЖНІЙ <see cref="Ecr.Expressions.Binding.DependencyExtractor"/>
    /// (Registry-ребро, <c>KindRegistry</c>), той самий, що будує
    /// <c>cfg.FormulaDependency</c> формул шаблону: у правил рядків там немає.
    /// Правило без літерала <c>REGFIELD</c> навіть не розбирається — нуль
    /// роботи для таблиць без нього.
    ///
    /// ⚠ Лише посилання на СВОЮ таблицю: контекст правила читає колонку за
    /// кодом у своїй таблиці (<c>ScopeContext</c>), чужих таблиць він не бачить.
    /// </remarks>
    public IReadOnlyList<(int ColumnDefId, string FieldCode)> RegistryFieldReads(
        TableDef table, Domain.Entities.Configuration.TemplateVersionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(snapshot);

        var found = new HashSet<(int ColumnDefId, string FieldCode)>();
        Ecr.Expressions.Binding.DependencyExtractor? extractor = null;

        foreach (var rule in table.ValidationRules)
        {
            if (!rule.IsActive
                || rule.Expression.IndexOf("REGFIELD", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            var parsed = ParseRule(rule.Expression);
            if (!parsed.IsSuccess || parsed.Expression is null)
            {
                // Зламане правило звітує `Evaluate` (ECR-VAL-RULE) — тут нема що читати.
                continue;
            }

            extractor ??= new Ecr.Expressions.Binding.DependencyExtractor(
                new Ecr.Expressions.Binding.ReferenceResolver(snapshot),
                new Ecr.Expressions.Binding.RangeExpander());

            foreach (var dependency in extractor.Extract(parsed.Expression.Root, table.Id, currentRowKey: null))
            {
                if (dependency.DependsOnKind == Ecr.Expressions.Binding.DependencyExtractor.KindRegistry
                    && dependency.TableDefId == table.Id
                    && dependency.ColumnDefId is { } columnDefId
                    && dependency.FilterJson is { } fieldCode)
                {
                    found.Add((columnDefId, fieldCode));
                }
            }
        }

        return [.. found];
    }

    private void Evaluate(
        ValidationRule rule,
        ValidationEvaluationContext context,
        int tableDefId,
        string? rowKey,
        string? columnCode,
        string language,
        List<ValidationMessage> messages,
        bool partialContext)
    {
        var parsed = ParseRule(rule.Expression);
        if (!parsed.IsSuccess || parsed.Expression is null)
        {
            messages.Add(Broken(rule, tableDefId, rowKey, columnCode, language, ValidationMessageTemplates.RuleParseError,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["rule"] = rule.Code.ToString(),
                    ["detail"] = parsed.Diagnostics.Count > 0 ? parsed.Diagnostics[0].Message : string.Empty,
                }));
            return;
        }

        var result = formulaEngine.Evaluate(parsed.Expression, context);
        var value = result.Value;

        // ⛔ A2-02: на шляху PATCH контекст неповний (коміркове правило бачить лише
        // свою колонку, рядкове — лише надіслані комірки), і `[Mass] <= [Limit]`
        // давало Null → Warning «did not return a logical answer: Null» на
        // КОРЕКТНИХ даних. Null тут — «не обчислено», не зламане правило; повну
        // оцінку дає «Перевірити»/подання. Помилки (#VALUE, #REF…) і нелогічні
        // типи (число, текст) і далі повідомляються.
        if (partialContext && value.Type == ExpressionValueType.Null)
        {
            return;
        }

        // ⚠ Помилка ОБЧИСЛЕННЯ виразу — це Warning про несправне ПРАВИЛО, а не
        // Error даних. Інакше зламане правило заблокувало б роботу з цілком
        // коректними даними, і виправити його змогла б лише людина з доступом
        // до конфігурації — тобто не той, хто зараз заповнює звіт.
        if (value.IsError || value.Type != ExpressionValueType.Boolean)
        {
            // ✎ RC5: вичерпаний бюджет (20 000 кроків або глибина 96) — не «нелогічна
            // відповідь #BUDGET», а формула, завелика для одного обчислення: автор
            // має розбити її, і текст каже саме це, а не голий код.
            if (value.IsError && value.ErrorCode == Ecr.Expressions.ExpressionErrors.BudgetExceeded)
            {
                messages.Add(Broken(rule, tableDefId, rowKey, columnCode, language, ValidationMessageTemplates.RuleBudget,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["rule"] = rule.Code.ToString(),
                    }));
                return;
            }

            var reason = value.ErrorCode ?? value.Type.ToString();
            messages.Add(Broken(rule, tableDefId, rowKey, columnCode, language, ValidationMessageTemplates.RuleNotLogical,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["rule"] = rule.Code.ToString(),
                    ["reason"] = reason,
                }));
            return;
        }

        if ((bool)value.Value!)
        {
            return;
        }

        // ⛔ D-10/L-6: на неповному контексті `false` від правила, що прочитало
        // ненадіслану комірку (`[s] = '' OR …` над Null), — не порушення даних:
        // комірка просто ще не в зрізі. Повну оцінку дає «Перевірити»/подання;
        // коли ВСІ входи правила надіслані — Error лишається як був.
        if (partialContext && context.ReadUnseenCell)
        {
            return;
        }

        // ⛔ B-11 (UX-аудит, четвертий раунд): було жорстко `.Get("en")`
        // незалежно від того, якою мовою прийшов запит — RU/KZ-користувач
        // бачив АНГЛІЙСЬКИЙ текст правила, хоча методолог, який писав правило,
        // переклад дав. `LocalizedText.Get` сам робить fallback на `en`, коли
        // перекладу для мови запиту немає.
        messages.Add(new ValidationMessage(
            rule.Severity, rule.Code, rule.MessageL10n.Get(language) ?? rule.Code, tableDefId, rowKey, columnCode,
            // Блокує запис ЛИШЕ комірковий Error (R-B3, D-90): заборона
            // зберегти проміжний стан зробила б роботу з великою таблицею
            // неможливою.
            rule.BlocksSave));
    }

    private static ValidationMessage Broken(
        ValidationRule rule, int tableDefId, string? rowKey, string? columnCode, string language, string key,
        Dictionary<string, string> parameters)
        => new(ValidationSeverity.Warning, BrokenRuleCode, ValidationMessageTemplates.Render(key, language, parameters),
            tableDefId, rowKey, columnCode, BlocksSave: false, MessageKey: key, Params: parameters);

    /// <summary>
    /// Текст структурного порушення для клієнта.
    /// </summary>
    /// <remarks>
    /// ⛔ До цього виправлення тут ішов ГОЛИЙ код <paramref name="structuralCode"/>
    /// (<c>"ECR-CELL-0422"</c>) — те саме значення, що <c>ColumnDef.ValidateValue</c>
    /// повертає як код, а не як текст. Найчастіший шлях сюди — очищена
    /// обов'язкова комірка: оператор бачив у підказці буквально код помилки
    /// замість пояснення, що робити.
    ///
    /// ⚠ Розпізнається лише ЦЕЙ конкретний випадок (порожнє значення в
    /// обов'язковій колонці — той самий предикат, що й гілка 3 у
    /// <c>ColumnDef.ValidateValue</c>). Решта причин <c>ECR-CELL-0422</c>
    /// (невідповідність типу, точність/масштаб) на практиці не долітають
    /// сюди непоміченими: тип відсіює <c>CellValueReader</c> зі своїм
    /// людським текстом ДО виклику цього методу — див. коментар класу.
    /// Розширювати цей метод на решту причин — окрема задача, не ця.
    /// </remarks>
    // T2-07: повертає ще й ключ каталогу та підстановки — збережений результат локалізується на читанні
    // (GetValidationResultHandler); текст тут — мовою запиту (синхронний шлях без каталогу,
    // ValidationMessageTemplates). Невпізнана причина — голий код без ключа.
    private static (string Text, string? Key, IReadOnlyDictionary<string, string>? Params) StructuralMessage(
        ColumnDef column, Domain.ValueObjects.CellValueData value, string structuralCode, string language)
    {
        if (structuralCode != "ECR-CELL-0422")
        {
            return (structuralCode, null, null);
        }

        string key;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["column"] = MessageNames.Text(column.HeaderL10n, language, column.Code) };

        if (column.IsRequired && value.IsEmpty && value.IsWellFormed())
        {
            key = ValidationMessageTemplates.ColumnRequired;
        }
        // T1-02: Scale/Precision колонки — відмова з причиною, а не голий код.
        else if (column.DataType == CellDataType.Decimal && value.ValueNumeric is { } number
                 && column.Scale is { } scale
                 && decimal.Round(number, scale, MidpointRounding.AwayFromZero) != number)
        {
            key = ValidationMessageTemplates.ColumnScale;
            parameters["scale"] = scale.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (column.DataType == CellDataType.Decimal && value.ValueNumeric is { } wide
                 && !column.FitsPrecision(wide))
        {
            key = ValidationMessageTemplates.ColumnPrecision;
            parameters["precision"] = Convert.ToString(column.Precision, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }
        // RC5: текст довший за стовпець сховища — відмова з довжиною й межею, а не голий код.
        else if (value.ValueString is { } text && text.Length > ColumnDef.MaxStringLength)
        {
            key = ValidationMessageTemplates.ColumnMaxLength;
            parameters["maxLength"] = ColumnDef.MaxStringLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
            parameters["actualLength"] = text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            return (structuralCode, null, null);
        }

        return (ValidationMessageTemplates.Render(key, language, parameters), key, parameters);
    }

    private static SingleCellContext CellContext(
        ColumnDef column, Domain.ValueObjects.CellValueData value, IReadOnlyDictionary<string, ExpressionValue> headers,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, ExpressionValue>>? registryFields)
        => new SingleCellContext(column.Code, CellValueMapping.ToExpressionValue(value, ExpressionValue.Null), registryFields)
        {
            Headers = headers,
        };

    /// <summary>Контекст правила рівня комірки: видно рівно одну колонку.</summary>
    private sealed class SingleCellContext(
        string columnCode, ExpressionValue value,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, ExpressionValue>>? registryFields)
        : ValidationEvaluationContext(registryFields)
    {
        public override IReadOnlyList<ExpressionValue> Read(CellReferenceNode reference)
        {
            ArgumentNullException.ThrowIfNull(reference);
            if (!string.Equals(reference.ColumnSelector, columnCode, StringComparison.OrdinalIgnoreCase))
            {
                ReadUnseenCell = true;
                return [ExpressionValue.Null];
            }

            return [value];
        }
    }

    /// <summary>Контекст правила рівня рядка і вище.</summary>
    private sealed class ScopeContext(
        IValidationContext inner,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, ExpressionValue>>? registryFields)
        : ValidationEvaluationContext(registryFields)
    {
        public override IReadOnlyList<ExpressionValue> Read(CellReferenceNode reference)
        {
            ArgumentNullException.ThrowIfNull(reference);

            var raw = reference.Row is RowSelector.Single single
                ? inner.GetCell(single.RowKey, reference.ColumnSelector)
                : inner.GetCell(reference.ColumnSelector);

            // D-10/L-6: комірка, якої немає в надісланому зрізі, — не «порожня»,
            // а «невідома». Контекст без IPartialValidationContext (повний зріз,
            // тести) нічого не позначає: там Null — справжня порожнеча.
            if (raw is null && inner is IPartialValidationContext partial
                && !partial.IsKnown(reference.Row is RowSelector.Single s ? s.RowKey : null, reference.ColumnSelector))
            {
                ReadUnseenCell = true;
            }

            return [FromObject(raw)];
        }

        // ⛔ `long` — id запису довідника з Lookup-комірки
        // (`CellValueMapping.ToRuleValue`). Без цієї гілки він ішов у `Text`, і
        // `REGFIELD` на «Перевірити»/поданні давав `#VALUE` (D16-04). `int` —
        // `ValueUnitId`; інших цілих `ToRuleValue` не віддає.
        private static ExpressionValue FromObject(object? raw)
            => raw switch
            {
                null => ExpressionValue.Null,
                decimal number => ExpressionValue.Number(number),
                long number => ExpressionValue.Number(number),
                int number => ExpressionValue.Number(number),
                bool flag => ExpressionValue.Boolean(flag),
                DateTime date => ExpressionValue.Date(date),
                _ => ExpressionValue.Text(raw.ToString() ?? string.Empty),
            };
    }
}

/// <summary>
/// D-10/L-6: контекст неповного зрізу (PATCH) вміє сказати, чи є комірка в зрізі.
/// <c>GetCell</c> = <c>null</c> для ненадісланої й для стертої комірки; стерта —
/// <c>IsKnown</c> = <c>true</c> (користувач очистив її свідомо), ненадіслана — <c>false</c>.
/// </summary>
public interface IPartialValidationContext : IValidationContext
{
    /// <summary>Чи є комірка (рядок за ключем або поточний, якщо <c>null</c>) у надісланому зрізі.</summary>
    public bool IsKnown(string? rowKey, string columnCode);
}

/// <summary>Контекст для правил рівня рядка і вище.</summary>
public interface IValidationContext
{
    /// <summary>Значення комірки поточного рядка.</summary>
    public object? GetCell(string columnCode);

    /// <summary>Значення комірки конкретного рядка таблиці.</summary>
    public object? GetCell(string rowKey, string columnCode);
}
