using System.Globalization;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;

namespace Ecr.Expressions.Evaluation;

/// <summary>
/// Обчислює AST. Уся арифметика — в <see cref="decimal"/>: порядок додавання
/// <c>float</c> змінює результат, і звірка з еталоном стає неможливою (D-30).
/// </summary>
/// <remarks>
/// ⛔ **Обчислювач знає ДІАЛЕКТ.** До кроку <c>I.14</c> він викликав функції
/// за одним каталогом на обидві мови, і <c>POWER(2;3)</c> у методології
/// рахувався нашим вигаданим набором, хоча чинний рушій такого імені не знає
/// (<c>Q-082</c>). Діалект береться з <c>ParsedExpression.Dialect</c> — тобто
/// з того самого розбору, який ім'я і прийняв: інакше приймати й рахувати
/// могли б різні мови.
/// </remarks>
/// <param name="functions">Каталог функцій діалекту шаблонів.</param>
/// <param name="arithmetic">
/// Арифметика, якою рахуються функції діалекту методологій.
/// </param>
public sealed class Evaluator(
    Functions.FunctionRegistry functions, IEvaluationArithmetic arithmetic)
{
    /// <summary>Найбільший показник, який оператор <c>^</c> ще підносить.</summary>
    /// <remarks>
    /// ⛔ Та сама межа, що й у <see cref="Functions.DecimalMath.Pow"/>, і з тієї
    /// самої причини (аудит 2026-09-16, §2.4): без неї `1.0001 ^ 5000000` —
    /// цілком коректний decimal — з'їдав нічний масовий перерахунок цілком.
    /// Показник понад тисячу в методології викидів не трапляється; помилка
    /// вводу — трапляється.
    /// </remarks>
    private const int MaxIntegerExponent = 1000;

    /// <summary>
    /// Скільки КРОКІВ дозволено одному обчисленню виразу.
    /// </summary>
    /// <remarks>
    /// ⛔ **Число виведене із заміру, а не з обережності**
    /// (<c>ExpressionEvaluationBudgetTests</c>, стенд
    /// <c>ExpressionBudgetReachabilityTests</c> у <c>Ecr.Application.Tests</c>).
    /// До цієї межі вираз, припустимий за ВСІМА наявними правилами — парсер,
    /// тайп-чекер, юніт-чекер, whitelist функцій, межа глибини
    /// <see cref="Parsing.Parser.MaxRecursionDepth"/>, межа довжини виразу в
    /// 2000 символів (<c>cfg.FormulaDef.Expression</c>) — обчислювався
    /// **16.8 секунди з 5.4 ГБ алокацій** на ОДНУ колонкову формулу над ОДНІЄЮ
    /// таблицею за ОДИН період. Вираз: тридцять предикатних агрегатів
    /// (<c>SUM([Items].[WHERE [WasteType] = 'W-01'].[Amount])</c>) через <c>+</c>,
    /// 1587 символів; таблиця — 471 рядок, тобто **найважча таблиця чинного
    /// `.xlsm`** (<c>Ecr.DataGen.DistributionProfile.MaxRowsPerTable</c>), а не
    /// вигаданий обсяг. Зростання квадратичне: ті самі тридцять агрегатів на
    /// 30 рядках дають 48 мс, на 471 — 16 820 мс (у 15.7 раза більше рядків,
    /// у 348 разів більше часу).
    ///
    /// ⚠ **Запас над чинними формами — названий числом, а не словом.**
    /// Заміряно тим самим лічильником (<c>EvaluationBudgetTests</c>), таблиця —
    /// ті самі 471 рядок:
    /// <list type="bullet">
    /// <item>посилання на комірку (<c>[Amount]</c>) — <b>1</b> крок;</item>
    /// <item>агрегат над діапазоном усієї таблиці — <b>472</b> кроки
    /// (запас <b>42×</b>);</item>
    /// <item>предикатний агрегат над усією таблицею — <b>2 356</b> кроків
    /// (запас <b>8.5×</b>);</item>
    /// <item>дванадцять складених агрегатів над діапазоном — <b>5 675</b>
    /// кроків (запас <b>3.5×</b>);</item>
    /// <item>тридцять складених ПРЕДИКАТНИХ агрегатів — ~70 000 кроків, тобто
    /// саме те, що межа зупиняє.</item>
    /// </list>
    /// Корпус на це й розрахований: на ~10 000 формул чинного шаблону припадає
    /// 245 викликів <c>SUM</c> (<c>docs/reference/as-is/01-as-is-overview.md</c>
    /// §3.1) — агрегати поодинокі, а не складені по тридцять в один вираз.
    ///
    /// ⚠ **Межа — НА ВИКЛИК**, і це не спрощення: <c>reference/backend/B18</c>
    /// §14.7 формулює вимогу дослівно так («ліміти часу і пам'яті **на
    /// виклик**»). Вартість прогону над таблицею — це кількість рядків, помножена
    /// на ціну одного виклику, і обмежує її окремий механізм поверхом вище
    /// (<c>CalculationOrchestrator</c>, токен скасування). Межа тут не робить
    /// довге обчислення миттєвим — вона робить ціну ОДНОГО виклику скінченною і
    /// незалежною від розміру таблиці.
    /// </remarks>
    public const int MaxEvaluationSteps = 20_000;

    /// <summary>
    /// Найдовший текст, який дає конкатенація (<c>&amp;</c> і <c>+</c> двох текстів), знаків: стовпець сховища
    /// (<see cref="Ecr.Domain.Entities.Configuration.ColumnDef.MaxStringLength"/>, 1 000). Довший результат —
    /// <c>#VALUE</c>, а не текст (PSS-31).
    /// </summary>
    /// <remarks>
    /// ⛔ Межа кроків не бачить ДОВЖИНИ: <c>v1 = v0 &amp; v0; v2 = v1 &amp; v1; …</c> — по кроку на оператор, але текст
    /// подвоюється щоразу, і тридцять операторів дають гігабайт. Текст довший за стовпець однаково не записався б, тож
    /// межа не відбирає жодного значення, яке могло б дійти до комірки.
    /// </remarks>
    public const int MaxConcatenatedTextLength = Ecr.Domain.Entities.Configuration.ColumnDef.MaxStringLength;

    /// <summary>
    /// Обчислювач із арифметикою <see cref="StrictDecimalArithmetic"/>.
    /// </summary>
    /// <param name="functions">Каталог функцій діалекту шаблонів.</param>
    /// <remarks>
    /// ⚠ <c>Strict</c> тут — не рішення про режим версії, а те, що обчислювач
    /// робив і доти: наскрізний <c>decimal</c>. Підстановка
    /// <see cref="LegacyDoubleArithmetic"/> за <c>NumericMode</c> версії — крок
    /// <c>I.7</c> (<c>MaskedZero</c>); доти жоден шлях не просить іншої, і
    /// мовчазний вибір мусить збігатися з попередньою поведінкою, а не бути
    /// новим твердженням про числа.
    /// </remarks>
    public Evaluator(Functions.FunctionRegistry functions)
        : this(functions, new StrictDecimalArithmetic())
    {
    }

    /// <summary>
    /// Той самий обчислювач з іншою арифметикою.
    /// </summary>
    /// <param name="other">Арифметика режиму (<see cref="EvaluationArithmetics.For"/>).</param>
    /// <returns>Новий екземпляр із тим самим каталогом функцій.</returns>
    /// <remarks>
    /// ⚠ Новий екземпляр, а не поле, яке перемикають. Обчислювач один на
    /// застосунок і працює з багатьох потоків одразу: змінюване поле режиму
    /// означало б, що прогін <c>Legacy</c> здатен посеред виразу почати
    /// рахувати в <c>decimal</c>, бо сусідній потік перемкнув його на
    /// <c>Strict</c>. Помилку такого роду не відтворює жоден тест.
    ///
    /// ⚠ Дешево: обидва поля — посилання, і обидві арифметики без стану.
    /// </remarks>
    public Evaluator WithArithmetic(IEvaluationArithmetic other) => new(functions, other);

    /// <summary>Обчислює вираз у контексті.</summary>
    /// <param name="node">Корінь дерева.</param>
    /// <param name="context">Джерело даних.</param>
    /// <param name="dialect">
    /// Діалект — визначає, за яким каталогом викликаються функції.
    /// </param>
    /// <remarks>
    /// ⛔ Бюджет (<see cref="MaxEvaluationSteps"/>) заводиться ТУТ, на вході в
    /// обчислення, і живе рівно до виходу. Поле обчислювача було б помилкою:
    /// обчислювач один на застосунок і працює з багатьох потоків одразу — див.
    /// <see cref="WithArithmetic"/>.
    ///
    /// ⚠ Якщо контекст уже НЕСЕ бюджет (<see cref="IBudgetedEvaluationContext"/>),
    /// свіжий не заводиться: це вкладене обчислення — умова предиката над
    /// черговим рядком, — і воно мусить витрачати бюджет зовнішнього. Інакше
    /// сканування таблиці всередині <c>Read</c> було б для бюджету невидиме, і
    /// межа не ловила б саме той випадок, заради якого заведена.
    /// </remarks>
    public ExpressionValue Evaluate(
        AstNode node, IEvaluationContext context, ExpressionDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(context);

        if (context is not IBudgetedEvaluationContext budgeted)
        {
            return Evaluate(node, context, dialect, new EvaluationBudget(MaxEvaluationSteps));
        }

        if (budgeted.Budget is { } inherited)
        {
            return Evaluate(node, context, dialect, inherited);
        }

        budgeted.Budget = new EvaluationBudget(MaxEvaluationSteps);
        try
        {
            return Evaluate(node, context, dialect, budgeted.Budget);
        }
        finally
        {
            budgeted.Budget = null;
        }
    }

    /// <summary>Обчислює вираз у контексті під заданим бюджетом.</summary>
    /// <param name="node">Корінь дерева.</param>
    /// <param name="context">Джерело даних.</param>
    /// <param name="dialect">Діалект.</param>
    /// <param name="budget">Бюджет кроків; спільний на все обчислення.</param>
    public ExpressionValue Evaluate(
        AstNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(budget);

        var values = EvaluateGroup(node, context, dialect, budget);

        // Скалярна позиція, а в неї потрапив діапазон: одного значення немає.
        // Порожній діапазон дає null, кілька значень — #VALUE, бо мовчки взяти
        // перший елемент означало б рахувати не те, що написано.
        return values.Count switch
        {
            1 => values[0],
            0 => ExpressionValue.Null,
            _ => ExpressionValue.Error(ExpressionErrors.BadValue),
        };
    }

    /// <summary>
    /// Обчислює вузол як ГРУПУ значень: посилання-діапазон дає їх багато.
    /// </summary>
    /// <remarks>
    /// ⛔ Саме тут списується ОСНОВНА вартість, і саме тому — за <b>кількістю
    /// значень</b>, які повернув <c>Read</c>, а не за одним кроком на вузол.
    /// Вузол <c>[Main].[r0000:r0470].[Amount]</c> у дереві один, а коштує 471
    /// прочитану комірку плюс розкриття діапазону; рахувати його за одиницю
    /// означало б, що бюджет не бачить рівно того, що дорого.
    /// </remarks>
    private IReadOnlyList<ExpressionValue> EvaluateGroup(
        AstNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        if (node is not CellReferenceNode reference)
        {
            return [EvaluateScalar(node, context, dialect, budget)];
        }

        if (budget.IsExhausted)
        {
            return [ExpressionValue.Error(ExpressionErrors.BudgetExceeded)];
        }

        var values = context.Read(reference);

        return budget.TryConsume(values.Count)
            ? values
            : [ExpressionValue.Error(ExpressionErrors.BudgetExceeded)];
    }

    /// <summary>
    /// Обчислює вузол як ОДНЕ значення — і це єдине місце, де обчислювач
    /// спускається вглиб.
    /// </summary>
    /// <remarks>
    /// ⛔ **Сторож глибини стоїть ТУТ і більше ніде, і цей набір перевірений на
    /// мінімальність, а не вгаданий.** Кожне рекурсивне ребро обчислювача —
    /// обидві гілки <see cref="Binary"/>, <see cref="Unary"/>,
    /// <see cref="Conditional"/>, аргументи функції через
    /// <see cref="TemplateCall"/>/<see cref="MethodologyCall"/>, гілки
    /// <see cref="If"/>/<see cref="Ifs"/>, запасна гілка <c>IFERROR</c> —
    /// замикається назад саме сюди, прямо або через
    /// <see cref="EvaluateGroup"/>. Тому один беззастережний сторож на вході
    /// розриває КОЖЕН цикл у графі викликів. Що інших циклів не лишилося,
    /// доводить не око, а <c>EvaluatorRecursionCoverageTests</c>: він будує
    /// граф із тексту цього файла, викидає з нього цей метод і вимагає
    /// ациклічного залишку — так само, як <c>ParserRecursionCoverageTests</c>
    /// робить для парсера.
    ///
    /// ⛔ Жодна з двох наявних меж цього не ловила, і саме тому потрібна третя.
    /// Плаский ланцюг <c>1+1+…+1</c> розбирається ЦИКЛОМ
    /// (<c>ParseAdditive</c>), тож <see cref="Parsing.Parser.MaxRecursionDepth"/>
    /// мовчить — а дерево виходить лівим гребенем глибиною в кількість
    /// доданків. Коштує він ~2000 кроків із дозволених 20 000, тож
    /// <see cref="MaxEvaluationSteps"/> мовчить теж. Мовчали обидві, а процес
    /// помирав (<see cref="EvaluationBudget.MaxNestingDepth"/>).
    ///
    /// ⚠ Відмова — ЗНАЧЕННЯ <c>#BUDGET</c>, а не виняток, і не окремий код.
    /// Причина та сама, що й у вичерпаного бюджету кроків
    /// (<see cref="ExpressionErrors.BudgetExceeded"/>): вираз правильний, але
    /// завеликий для одного обчислення, і дія автора одна — розбити формулу.
    /// </remarks>
    private ExpressionValue EvaluateScalar(
        AstNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        // ⚠ Один крок на КОЖЕН вузол, а не лише на читання: вираз без жодного
        // посилання теж має скінченну ціну, і бюджет, сліпий до неї, лишив би
        // відкритим шлях, який ми просто не здогадалися виміряти.
        if (!budget.TryConsume())
        {
            return ExpressionValue.Error(ExpressionErrors.BudgetExceeded);
        }

        if (!budget.EnterNesting())
        {
            return ExpressionValue.Error(ExpressionErrors.BudgetExceeded);
        }

        try
        {
            return node switch
            {
                LiteralNode literal => Literal(literal),
                UnaryNode unary => Unary(unary, context, dialect, budget),
                BinaryNode binary => Binary(binary, context, dialect, budget),
                ConditionalNode conditional => Conditional(conditional, context, dialect, budget),
                FunctionNode function => Function(function, context, dialect, budget),
                SymbolReferenceNode symbol => Symbol(symbol, context),
                PeriodPropertyNode period => Period(period, context),
                RowFieldNode row => RegistryForms.RowField(row, context),
                CellReferenceNode reference => Evaluate(reference, context, dialect, budget),
                _ => ExpressionValue.Error(ExpressionErrors.BadValue),
            };
        }
        finally
        {
            // ⚠ Саме `finally`, а не рядок після `switch`: рівень мусить
            // звільнятися й тоді, коли обчислення виходить звідси винятком.
            // Загублений вихід перетворив би межу ГЛИБИНИ на межу РОЗМІРУ —
            // двісті сусідніх аргументів `SUM` почали б відхилятися як
            // «занадто вкладені». У чернетці сторожа парсера така помилка була.
            budget.LeaveNesting();
        }
    }

    private static ExpressionValue Literal(LiteralNode node)
        => node.Type switch
        {
            ExpressionValueType.Number => ExpressionValue.Number((decimal)node.Value!),
            ExpressionValueType.Text => ExpressionValue.Text((string)node.Value!),
            ExpressionValueType.Boolean => ExpressionValue.Boolean((bool)node.Value!),
            ExpressionValueType.Date => ExpressionValue.Date((DateTime)node.Value!),
            _ => ExpressionValue.Null,
        };

    private ExpressionValue Unary(
        UnaryNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        var operand = EvaluateScalar(node.Operand, context, dialect, budget);
        if (operand.IsError)
        {
            return operand;
        }

        if (operand.IsNull)
        {
            return ExpressionValue.Null;
        }

        // ⛔ Аудит A4: заперечення НЕ звужує. Доти тут стояло
        // `operand.AsNumber()` — `(decimal)double` із округленням до 15
        // значущих цифр, — і `Legacy`-значення посеред формули ставало
        // `decimal`: `-(1/3)*3` давало −0.999999999999999 замість −1 (NCalc
        // 1.3.8 рахує `0 - x` у типі операнда), а `-(1/0)` — `#VALUE` замість
        // −∞. Заперечення точне в обох поданнях, тож подання зберігається.
        switch (node.Operator)
        {
            case UnaryOperator.Negate:
                if (operand.Type != ExpressionValueType.Number)
                {
                    return ExpressionValue.Error(ExpressionErrors.BadValue);
                }

                return operand.Value is double d
                    ? ExpressionValue.LegacyNumber(-d)
                    : ExpressionValue.Number(-(decimal)operand.Value!);

            // ⚠ Перевірка типу, а не `AsNumber() is not null`: той дає `null` і
            // для `±∞`/`NaN`, і для |x| > 7.9e28, тобто відкидав числа `Legacy`.
            case UnaryOperator.Plus:
                return operand.Type == ExpressionValueType.Number
                    ? operand
                    : ExpressionValue.Error(ExpressionErrors.BadValue);

            case UnaryOperator.Not:
                return operand.Type == ExpressionValueType.Boolean
                    ? ExpressionValue.Boolean(!(bool)operand.Value!)
                    : ExpressionValue.Error(ExpressionErrors.BadValue);

            default:
                return ExpressionValue.Error(ExpressionErrors.BadValue);
        }
    }

    /// <summary>
    /// Бінарний вузол: лівий гребінь бінарних вузлів обчислюється ЦИКЛОМ, а не
    /// рекурсією по лівій гілці.
    /// </summary>
    /// <remarks>
    /// ⛔ RC5: плаский ланцюг <c>a+b+c+…</c> парсер будує ЦИКЛОМ у ліве дерево
    /// глибиною N. Рекурсія по ньому робила межу глибини (96) межею РОЗМІРУ:
    /// сума зі 97 доданків мовчки давала <c>#BUDGET</c>, хоча кроків вона коштує
    /// ~200 із 20 000. Тепер глибину стека дає лише СПРАВЖНЯ вкладеність: праві
    /// піддерева, аргументи функцій, гілки <c>IF</c>.
    ///
    /// ⚠ Порядок обчислення той самий, що й у рекурсії, бо це той самий
    /// післяпорядковий обхід: спершу крайній лівий операнд, далі знизу вгору
    /// «обчислити правий → <see cref="ApplyBinary"/>». Правий операнд
    /// обчислюється й тоді, коли лівий уже помилка, як і раніше. Кроки списуються
    /// ПО ОДНОМУ НА КОЖЕН вузол зверху вниз — у тому ж порядку, що й у рекурсії, тож
    /// вичерпання бюджету припадає на ту саму точку, а 20 000 кроків лишається
    /// справжньою межею розміру (1000 доданків ≈ 2000 кроків).
    ///
    /// ⚠ Сплющується ЛІВИЙ гребінь будь-яких бінарних вузлів, а не лише
    /// однакового оператора: <c>a+b-c*d</c> — змішаний гребінь, і за
    /// послідовністю обчислення він нічим не відрізняється (оператор бере
    /// <see cref="ApplyBinary"/> з кожного вузла окремо). Асоціативність не
    /// залучена: порядок завжди «лівий, потім правий», як і в дереві.
    /// </remarks>
    private ExpressionValue Binary(
        BinaryNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        if (node.Left is not BinaryNode)
        {
            // Найчастіший випадок — без пулу й без циклу.
            var single = EvaluateScalar(node.Left, context, dialect, budget);
            var singleRight = EvaluateScalar(node.Right, context, dialect, budget);
            return ApplyBinary(single, singleRight, node.Operator);
        }

        // Кореневий вузол свій крок уже списав в EvaluateScalar. Решта гребеня
        // списується зверху вниз, і межа кроків зупиняє підрахунок ДО оренди
        // масиву: ланцюг у сто тисяч вузлів не виділяє нічого.
        var count = 1;
        for (var next = node.Left as BinaryNode; next is not null; next = next.Left as BinaryNode)
        {
            if (!budget.TryConsume())
            {
                return ExpressionValue.Error(ExpressionErrors.BudgetExceeded);
            }

            count++;
        }

        var spine = System.Buffers.ArrayPool<BinaryNode>.Shared.Rent(count);
        try
        {
            spine[0] = node;
            for (var i = 1; i < count; i++)
            {
                spine[i] = (BinaryNode)spine[i - 1].Left;
            }

            var value = EvaluateScalar(spine[count - 1].Left, context, dialect, budget);
            for (var i = count - 1; i >= 0; i--)
            {
                var right = EvaluateScalar(spine[i].Right, context, dialect, budget);
                value = ApplyBinary(value, right, spine[i].Operator);
            }

            return value;
        }
        finally
        {
            System.Buffers.ArrayPool<BinaryNode>.Shared.Return(spine, clearArray: true);
        }
    }

    /// <summary>
    /// Один крок бінарної операції над ВЖЕ обчисленими операндами — єдине місце
    /// правил: поширення помилки, виняток <c>null</c> для конкатенації, рівності й
    /// ділення, далі арифметика, порівняння, логіка.
    /// </summary>
    /// <param name="left">Значення лівого операнда.</param>
    /// <param name="right">Значення правого операнда.</param>
    /// <param name="op">Оператор.</param>
    private ExpressionValue ApplyBinary(ExpressionValue left, ExpressionValue right, BinaryOperator op)
    {
        // Помилка поширюється через операції: #DIV/0 + 1 = #DIV/0.
        // Перехопити її можна лише IFERROR (02b §6.4).
        if (left.IsError)
        {
            return left;
        }

        if (right.IsError)
        {
            return right;
        }

        switch (op)
        {
            // ⚠ ВИНЯТОК із правила поширення null: конкатенація трактує його
            // як порожній рядок. Інакше одна незаповнена комірка стирала б
            // увесь складений підпис.
            case BinaryOperator.Concat:
                return Concatenate(AsText(left), AsText(right));

            // ⚠ ДРУГИЙ виняток: рівність порівнює саму порожнечу.
            // null = null → TRUE, null = 1 → FALSE (02b §6.2).
            case BinaryOperator.Equal:
                return ExpressionValue.Boolean(AreEqual(left, right));

            case BinaryOperator.NotEqual:
                return ExpressionValue.Boolean(!AreEqual(left, right));
        }

        // ⚠ ТРЕТІЙ виняток, і найменш очевидний: ділення на null — це не
        // «невідомий результат», а неможлива операція, тому #DIV/0, а не null
        // (02b §6.4). Ділене при цьому null поширює як звичайно.
        if (op is BinaryOperator.Divide or BinaryOperator.Modulo && right.IsNull)
        {
            return ExpressionValue.Error(ExpressionErrors.DivideByZero);
        }

        // Скрізь далі null ПОШИРЮЄТЬСЯ: null * 0 = null, а НЕ 0. Нуль тут був
        // би стверджуванням «добуток точно нульовий», хоча множник невідомий.
        if (left.IsNull || right.IsNull)
        {
            return ExpressionValue.Null;
        }

        // `+` на двох ТЕКСТАХ конкатенує (AF-формули на кшталт `!A + '_' + !B`). Null сюди не
        // доходить — він поширюється вище, як у решти арифметики (на відміну від `&`).
        // Текст + не-текст лишається #VALUE.
        if (op == BinaryOperator.Add
            && left.Type == ExpressionValueType.Text
            && right.Type == ExpressionValueType.Text)
        {
            return Concatenate(AsText(left), AsText(right));
        }

        return op switch
        {
            BinaryOperator.Add => Arithmetic(left, right, op),
            BinaryOperator.Subtract => Arithmetic(left, right, op),
            BinaryOperator.Multiply => Arithmetic(left, right, op),
            BinaryOperator.Divide => Arithmetic(left, right, op),
            BinaryOperator.Modulo => Arithmetic(left, right, op),
            BinaryOperator.Power => Arithmetic(left, right, op),
            BinaryOperator.Less or BinaryOperator.LessOrEqual
                or BinaryOperator.Greater or BinaryOperator.GreaterOrEqual => Compare(left, right, op),
            BinaryOperator.And or BinaryOperator.Or => Logic(left, right, op),
            _ => ExpressionValue.Error(ExpressionErrors.BadValue),
        };
    }

    /// <summary>
    /// Конкатенація з межею довжини <see cref="MaxConcatenatedTextLength"/>: довжина перевіряється ДО склеювання, тож
    /// довгий рядок не будується взагалі (PSS-31).
    /// </summary>
    private static ExpressionValue Concatenate(string left, string right)
        => (long)left.Length + right.Length > MaxConcatenatedTextLength
            ? ExpressionValue.Error(ExpressionErrors.BadValue)
            : ExpressionValue.Text(left + right);

    /// <summary>
    /// Арифметика бінарного оператора.
    /// </summary>
    /// <remarks>
    /// ⛔ Чотири дії і залишок рахує <see cref="IEvaluationArithmetic"/>, а не
    /// цей метод. Доти він рахував їх САМ, у <c>decimal</c>, незалежно від
    /// режиму версії — і <c>LegacyDoubleArithmetic.Binary</c>, написаний і
    /// покритий тестами на кроці <c>I.4</c>, на шлях операторів не потрапляв
    /// узагалі: його кликали лише функції (<c>I.14</c>).
    ///
    /// ⚠ Наслідок був той самий, що завжди в цьому пакеті, — тихий. У
    /// <c>Legacy</c> вираз <c>1/0</c> давав <c>#DIV/0</c>, тоді як чинний
    /// рушій дає <c>+∞</c> (виміряно), і саме це <c>+∞</c> він далі маскує в
    /// нуль. Тобто режим, що існує заради відтворення чисел, на найпростішому
    /// діленні відтворював інше.
    ///
    /// ⛔ <see cref="BinaryOperator.Power"/> НЕ делегується, і це не пропуск.
    /// Тут степінь із дробовим показником — помилка-значення, а
    /// <c>DecimalMath.Pow</c> в арифметиці її рахує; делегування мовчки
    /// змінило б <c>2 ^ 0.5</c> у шаблонах із <c>#VALUE</c> на число. У
    /// діалекті методологій <c>^</c> не існує взагалі — парсер відхиляє його
    /// як <c>ECR-CALC-0431</c>, — тож цей оператор буває лише в шаблонах.
    /// </remarks>
    /// <param name="left">Ліве значення.</param>
    /// <param name="right">Праве значення.</param>
    /// <param name="op">Оператор.</param>
    private ExpressionValue Arithmetic(ExpressionValue left, ExpressionValue right, BinaryOperator op)
    {
        // Date − Date → Number (днів); Date + Number → Date (02b §5).
        if (left.Type == ExpressionValueType.Date || right.Type == ExpressionValueType.Date)
        {
            return DateArithmetic(left, right, op);
        }

        if (op == BinaryOperator.Power)
        {
            return left.AsNumber() is { } b1 && right.AsNumber() is { } e1
                ? Power(b1, e1)
                : ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        switch (op)
        {
            case BinaryOperator.Add:
            case BinaryOperator.Subtract:
            case BinaryOperator.Multiply:
            case BinaryOperator.Divide:
            case BinaryOperator.Modulo:
                return arithmetic.Binary(left, right, op);

            default:
                return ExpressionValue.Error(ExpressionErrors.BadValue);
        }
    }

    /// <summary>
    /// Степінь у <see cref="decimal"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>Math.Pow</c> не використовується: він рахує в <c>double</c>, а
    /// <c>D-30</c> забороняє <c>float</c>/<c>double</c> в обчисленнях — звірка
    /// з еталоном після цього неможлива. Цілий показник підноситься множенням;
    /// дробовий у діалекті шаблонів не трапляється і дає <c>#VALUE</c>, а не
    /// приблизне число.
    ///
    /// ⛔ Показник ОБМЕЖЕНИЙ, і піднесення — бінарне, O(log n) (аудит
    /// 2026-09-16, §2.4). До цього тут стояв звичайний <c>for</c>-цикл O(n) без
    /// жодної межі — та сама межа <c>|exponent| &lt;= 1000</c>, яку
    /// <see cref="Functions.DecimalMath.Pow"/> має від початку, тут була
    /// пропущена. Формула виду <c>1.0001 ^ [ВеликаКлітинка]</c> (показник у
    /// мільйонах — <c>decimal</c> не переповнюється, бо основа ≈1) виконувалась
    /// би надзвичайно довго всередині нічного масового перерахунку («мільйони
    /// викликів»): одна помилково введена формула підвішувала СПІЛЬНИЙ
    /// перерахунок. Межа — не про точність, а про те, що звіт мусить порахуватися.
    /// </remarks>
    private static ExpressionValue Power(decimal value, decimal exponent)
    {
        if (exponent != decimal.Truncate(exponent))
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        if (Math.Abs(exponent) > MaxIntegerExponent)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var power = (int)exponent;
        var negative = power < 0;
        power = Math.Abs(power);

        try
        {
            // Бінарне піднесення: log₂(n) множень замість n — так само, як у
            // `DecimalMath.PowerInt`, звідки взята й межа вище.
            var result = 1m;
            var factor = value;
            while (power > 0)
            {
                if ((power & 1) == 1)
                {
                    result *= factor;
                }

                power >>= 1;
                if (power > 0)
                {
                    factor *= factor;
                }
            }

            if (!negative)
            {
                return ExpressionValue.Number(result);
            }

            return result == 0m
                ? ExpressionValue.Error(ExpressionErrors.DivideByZero)
                : ExpressionValue.Number(1m / result);
        }
        catch (OverflowException)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }
    }

    private static ExpressionValue DateArithmetic(ExpressionValue left, ExpressionValue right, BinaryOperator op)
    {
        if (left.Type == ExpressionValueType.Date && right.Type == ExpressionValueType.Date)
        {
            return op == BinaryOperator.Subtract
                ? ExpressionValue.Number((decimal)((DateTime)left.Value! - (DateTime)right.Value!).TotalDays)
                : ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        if (left.Type == ExpressionValueType.Date && right.AsNumber() is { } days)
        {
            // ⚠ Поза 0001…9999 `AddDays` кидає; описка в числовій комірці (1e7 днів) — значення-помилка (аудит L7-03).
            try
            {
                return op switch
                {
                    BinaryOperator.Add => ExpressionValue.Date(((DateTime)left.Value!).AddDays((double)days)),
                    BinaryOperator.Subtract => ExpressionValue.Date(((DateTime)left.Value!).AddDays(-(double)days)),
                    _ => ExpressionValue.Error(ExpressionErrors.BadValue),
                };
            }
            catch (ArgumentOutOfRangeException)
            {
                return ExpressionValue.Error(ExpressionErrors.BadValue);
            }
        }

        return ExpressionValue.Error(ExpressionErrors.BadValue);
    }

    /// <summary>Впорядкування двох значень: <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>.</summary>
    /// <remarks>
    /// ⛔ Числа порівнюються через <c>AsDouble()</c>, а не <c>AsNumber()</c>
    /// (аудит 2026-09-16, §2.1). <c>AsNumber()</c> звужує до <c>decimal</c>, а
    /// <c>NaN</c>/±∞ у <c>decimal</c> не подаються взагалі — тож повертає
    /// <c>null</c>. Але в <c>LegacyDoubleArithmetic</c> <c>1/0</c> дає <c>+∞</c>
    /// як ЗНАЧЕННЯ, не помилку: це і є суть Legacy-режиму. Через звуження
    /// порівняння з таким значенням тихо давало <c>#VALUE</c>, хоча арифметичні
    /// оператори нескінченність зберігали коректно — дві половини одного
    /// режиму розходились.
    ///
    /// ⛔ Boolean теж має впорядкування (<c>FALSE &lt; TRUE</c>), і це не
    /// поблажливість (аудит 2026-09-16, §2.3): <c>TypeChecker.Comparable</c>
    /// приймає <c>[Flag1] &lt; [Flag2]</c> при ПУБЛІКАЦІЇ без жодної
    /// діагностики, а обчислення провалювалось у <c>#VALUE</c> для КОЖНОГО
    /// рядка. Формула, що публікується без помилок і ніколи не дає числа, —
    /// найгірший із двох варіантів; узгодження в бік «працює як у SQL і Excel»
    /// дешевше за заборону, яка зламала б уже опубліковані методології.
    ///
    /// ⛔ Аудит A6: числа впорядковує АРИФМЕТИКА режиму
    /// (<see cref="IEvaluationArithmetic.CompareNumbers"/>) — та сама, що рахує
    /// рівність (<see cref="AreEqual"/>), у БУДЬ-ЯКОМУ діалекті. Доти
    /// впорядкування завжди йшло в <c>double</c>, а рівність — у <c>decimal</c>,
    /// і для <c>1.0000000000000001</c> проти <c>1</c> виходило <c>&gt;=</c>,
    /// <c>&lt;=</c> і <c>&lt;&gt;</c> при <c>NOT &gt;</c>. <c>Strict</c>, шаблони
    /// і звіти — <c>decimal</c>; <c>Legacy</c> — <c>double</c>, там це і є NCalc.
    ///
    /// ⚠ Шаблони і звіти переведено в <c>decimal</c> рішенням координатора:
    /// сервер — джерело істини. Клієнтська підказка (<c>evaluate.ts</c>, JS
    /// <c>number</c>) на літералах із 16+ значущими цифрами — наближення; такі
    /// вирази — явні винятки <c>clientApproximation</c> у
    /// <c>expression-equivalence.json</c>.
    /// </remarks>
    private ExpressionValue Compare(ExpressionValue left, ExpressionValue right, BinaryOperator op)
    {
        int order;
        if (left.AsDouble() is { } a && right.AsDouble() is { } b)
        {
            // ⚠ NaN не впорядковується ні з чим: `NaN < 1`, `NaN >= 1` — обидва
            // false у IEEE 754, а `CompareTo` натомість вважає NaN меншим за
            // все. Тут це саме помилка значення, а не «менше».
            if (double.IsNaN(a) || double.IsNaN(b))
            {
                return ExpressionValue.Error(ExpressionErrors.BadValue);
            }

            order = arithmetic.CompareNumbers(left, right)!.Value;
        }
        else if (left.Type == ExpressionValueType.Boolean && right.Type == ExpressionValueType.Boolean)
        {
            order = ((bool)left.Value!).CompareTo((bool)right.Value!);
        }
        else if (left.Type == ExpressionValueType.Text && right.Type == ExpressionValueType.Text)
        {
            order = string.CompareOrdinal((string)left.Value!, (string)right.Value!);
        }
        else if (left.Type == ExpressionValueType.Date && right.Type == ExpressionValueType.Date)
        {
            order = ((DateTime)left.Value!).CompareTo((DateTime)right.Value!);
        }
        else
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        return ExpressionValue.Boolean(op switch
        {
            BinaryOperator.Less => order < 0,
            BinaryOperator.LessOrEqual => order <= 0,
            BinaryOperator.Greater => order > 0,
            _ => order >= 0,
        });
    }

    private static ExpressionValue Logic(ExpressionValue left, ExpressionValue right, BinaryOperator op)
    {
        if (left.Type != ExpressionValueType.Boolean || right.Type != ExpressionValueType.Boolean)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var a = (bool)left.Value!;
        var b = (bool)right.Value!;
        return ExpressionValue.Boolean(op == BinaryOperator.And ? a && b : a || b);
    }

    /// <remarks>
    /// ⛔ Числа порівнює АРИФМЕТИКА режиму, а не <c>AsNumber()</c> (аудит A5):
    /// звуження <c>double</c> до <c>decimal</c> округлювало до 15 знаків, і в
    /// <c>Legacy</c> <c>0.1 + 0.2 = 0.3</c> давало TRUE, а NCalc 1.3.8 — FALSE.
    /// У <c>Strict</c> і діалекті шаблонів це й далі <c>decimal</c>.
    /// </remarks>
    private bool AreEqual(ExpressionValue left, ExpressionValue right)
    {
        if (left.IsNull || right.IsNull)
        {
            return left.IsNull && right.IsNull;
        }

        if (arithmetic.CompareNumbers(left, right) is { } order)
        {
            return order == 0;
        }

        if (left.Type != right.Type)
        {
            return false;
        }

        return Equals(left.Value, right.Value);
    }

    private ExpressionValue Conditional(
        ConditionalNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        var condition = EvaluateScalar(node.Condition, context, dialect, budget);
        if (condition.IsError)
        {
            return condition;
        }

        if (condition.IsNull)
        {
            return ExpressionValue.Null;
        }

        if (condition.Type != ExpressionValueType.Boolean)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        // Обчислюється ЛИШЕ обрана гілка: інакше `x = 0 ? 0 : 1/x` давав би
        // #DIV/0 саме тоді, коли автор виразу від нього захищався.
        return (bool)condition.Value!
            ? EvaluateScalar(node.WhenTrue, context, dialect, budget)
            : EvaluateScalar(node.WhenFalse, context, dialect, budget);
    }

    /// <remarks>
    /// ⛔ Функції довідників (<see cref="RegistryForms"/>) перехоплюються ДО
    /// обох каталогів і в обох діалектах: <c>REGONE</c> обчислює умову над
    /// кожним рядком довідника ліниво, у власній області <c>ROW</c>, тож
    /// обчислити аргументи заздалегідь, як для звичайної функції, не можна.
    /// </remarks>
    private ExpressionValue Function(
        FunctionNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        if (RegistryForms.Handles(node.Name, dialect))
        {
            return RegistryCall(node, context, dialect, budget);
        }

        return dialect == ExpressionDialect.Methodology
            ? MethodologyCall(node, context, budget)
            : TemplateCall(node, context, dialect, budget);
    }

    /// <summary>
    /// Виклик спецформи довідника (FEATURE-REGISTRY-TABLES §5.4).
    /// </summary>
    /// <remarks>
    /// ⚠ Підвирази обчислюються через <see cref="EvaluateScalar"/> з ТИМ САМИМ
    /// бюджетом: кожен спуск проходить крізь сторожа глибини, а кожен рядок
    /// <c>REGONE</c> — крізь лічильник кроків. Контекст підвиразу може бути
    /// іншим — областю рядка, яку будує <see cref="RegistryForms"/>.
    /// </remarks>
    private ExpressionValue RegistryCall(
        FunctionNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
        => RegistryForms.Invoke(
            node, context, budget, (argument, scope) => EvaluateScalar(argument, scope, dialect, budget));

    /// <remarks>
    /// ⚠ Діалект ПЕРЕДАЄТЬСЯ далі, а не підміняється на <c>Template</c>: цим
    /// шляхом ходить і діалект звітів, чий <c>IN</c> у шаблонах не існує.
    /// </remarks>
    private ExpressionValue TemplateCall(
        FunctionNode node, IEvaluationContext context, ExpressionDialect dialect, EvaluationBudget budget)
    {
        // IFERROR обчислює запасну гілку тільки за потреби — інакше вона могла б
        // сама впасти й перетворити перехоплення на нову помилку.
        if (node.Name.Equals("IFERROR", StringComparison.OrdinalIgnoreCase) && node.Arguments.Count == 2)
        {
            var value = Evaluate(node.Arguments[0], context, dialect, budget);

            // ⛔ Вичерпаний бюджет НЕ перехоплюється через IFERROR: інакше
            // `IFERROR(<заважкий вираз>; 0)` давав би нуль, тобто виглядав би
            // як пораховане число, — і формула, яку зупинила межа, мовчки
            // потрапляла б у звіт з підробленим результатом.
            if (string.Equals(value.ErrorCode, ExpressionErrors.BudgetExceeded, StringComparison.Ordinal))
            {
                return value;
            }

            return value.IsError
                ? Evaluate(node.Arguments[1], context, dialect, budget)
                : value;
        }

        var groups = new List<IReadOnlyList<ExpressionValue>>(node.Arguments.Count);
        foreach (var argument in node.Arguments)
        {
            groups.Add(EvaluateGroup(argument, context, dialect, budget));
        }

        return functions.Invoke(node.Name, groups, context);
    }

    /// <summary>
    /// Виклик функції діалекту методологій — за <c>DialectCatalog</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Групування аргументів тут не потрібне: у діалекті методологій немає
    /// діапазонів за побудовою мови (<c>02b</c> §8), операнди — скаляри
    /// <c>@Arg</c>, <c>CST.X</c>, <c>!Formula</c>.
    ///
    /// ⛔ <c>if</c> і <c>ifs</c> обробляються ДО обчислення аргументів, і це не
    /// оптимізація. У NCalc гілки обчислюються ліниво, тому
    /// <c>if(@Volume = 0, 0, @Mass / @Volume)</c> у чинній системі не давав
    /// ділення на нуль. Порахувати обидві гілки означало б отримати
    /// нескінченність саме там, де автор від неї захищався.
    /// </remarks>
    private ExpressionValue MethodologyCall(
        FunctionNode node, IEvaluationContext context, EvaluationBudget budget)
    {
        if (string.Equals(node.Name, "if", StringComparison.Ordinal))
        {
            return If(node.Arguments, context, budget);
        }

        if (string.Equals(node.Name, "ifs", StringComparison.Ordinal))
        {
            return Ifs(node.Arguments, context, budget);
        }

        if (string.Equals(node.Name, RegistryForms.IfAbsent, StringComparison.Ordinal))
        {
            return IfAbsent(node.Arguments, context, budget);
        }

        var args = new List<ExpressionValue>(node.Arguments.Count);
        foreach (var argument in node.Arguments)
        {
            args.Add(EvaluateScalar(argument, context, ExpressionDialect.Methodology, budget));
        }

        // Хостова функція ($lookup, $call:f, $entry …): її обчислює контекст скрипта, а не
        // MethodologyFunctions. Аргументи вже обчислено вище під сторожем глибини, а `if`/`ifs`
        // відпрацювали раніше — тому гілки лишаються ліниві. Без хоста — #VALUE, а не виняток.
        if (node.Name.StartsWith('$'))
        {
            return context is IHostFunctionContext host
                   && host.TryInvokeHost(node.Name, args, budget, out var hosted)
                ? hosted
                : ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        return Functions.MethodologyFunctions.Invoke(node.Name, args, arithmetic, context);
    }

    /// <summary>
    /// <c>IfAbsent(value, other)</c>: the other value where the source is absent for a known cause (<see cref="RegistryMiss.IsAbsence"/>). Every
    /// other error goes on: a missing constant, two rows for one key, a broken reference, a division by zero.
    /// </summary>
    private ExpressionValue IfAbsent(IReadOnlyList<AstNode> args, IEvaluationContext context, EvaluationBudget budget)
    {
        if (args.Count != 2)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var value = EvaluateScalar(args[0], context, ExpressionDialect.Methodology, budget);
        return value.Miss is { IsAbsence: true }
            ? EvaluateScalar(args[1], context, ExpressionDialect.Methodology, budget)
            : value;
    }

    /// <summary>
    /// <c>if(cond, then, else)</c> — строго тримісний, гілки ліниві.
    /// </summary>
    /// <remarks>
    /// ⚠ Повертає і ТЕКСТ: у корпусі це <c>'В пределе норматива'</c>,
    /// <c>'Сверхнорматив'</c>. Тому тип результату в каталозі — <c>Null</c>
    /// («тип обраної гілки»), а не <c>Number</c>.
    /// </remarks>
    private ExpressionValue If(
        IReadOnlyList<AstNode> args, IEvaluationContext context, EvaluationBudget budget)
    {
        if (args.Count != 3)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var condition = EvaluateScalar(args[0], context, ExpressionDialect.Methodology, budget);
        if (Branch(condition) is not { } taken)
        {
            return condition.IsError || condition.IsNull
                ? condition
                : ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        return EvaluateScalar(args[taken ? 1 : 2], context, ExpressionDialect.Methodology, budget);
    }

    /// <summary>
    /// <c>ifs(c₁, v₁, …, типове?)</c> — перша істинна умова виграє.
    /// </summary>
    /// <remarks>
    /// ⛔ Ярус <c>Extension</c>: у NCalc 1.3.8 такої функції НЕМАЄ — виміряно
    /// (<c>tests/Ecr.Legacy.Probe</c>), хоча директива №05 §3 називає її серед
    /// 24. Тому у версії з <c>NumericMode = Legacy</c> її відхиляє публікація
    /// (<c>ECR-CALC-0433</c>): відтворювати їй нічого.
    ///
    /// ⚠ Без жодної істинної умови і без типового — <c>null</c>, а НЕ нуль.
    /// Нуль тут виглядав би як виміряне значення і потрапив би в підсумок
    /// звіту як реальний.
    /// </remarks>
    private ExpressionValue Ifs(
        IReadOnlyList<AstNode> args, IEvaluationContext context, EvaluationBudget budget)
    {
        if (args.Count < 2)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var pairs = args.Count / 2;
        for (var i = 0; i < pairs; i++)
        {
            var condition = EvaluateScalar(args[i * 2], context, ExpressionDialect.Methodology, budget);
            if (Branch(condition) is not { } taken)
            {
                return condition.IsError || condition.IsNull
                    ? condition
                    : ExpressionValue.Error(ExpressionErrors.BadValue);
            }

            if (taken)
            {
                return EvaluateScalar(args[(i * 2) + 1], context, ExpressionDialect.Methodology, budget);
            }
        }

        // Непарна кількість аргументів — останній типовий.
        return args.Count % 2 == 1
            ? EvaluateScalar(args[^1], context, ExpressionDialect.Methodology, budget)
            : ExpressionValue.Null;
    }

    /// <summary>
    /// Яку гілку обрати; <c>null</c> — умова не булева або зламана.
    /// </summary>
    private static bool? Branch(ExpressionValue condition)
        => condition.Type == ExpressionValueType.Boolean ? (bool)condition.Value! : null;

    private static ExpressionValue Symbol(SymbolReferenceNode node, IEvaluationContext context)
        => node.Kind switch
        {
            SymbolKind.Argument => context.GetArgument(node.Name),
            SymbolKind.Constant => context.GetConstant(node.Name),
            SymbolKind.Formula => context.GetFormulaResult(node.Name),
            SymbolKind.Header => context.GetHeader(node.Name),
            _ => ExpressionValue.Error(ExpressionErrors.BadValue),
        };

    private static ExpressionValue Period(PeriodPropertyNode node, IEvaluationContext context)
    {
        // ⛔ C1-03. Розбір відхиляє `[Period:±N].X` (`expr.calendarContextOffset`);
        // вузол із зсувом сюди дійти не мав би. Якщо дійде (дерево, зібране в
        // обхід розбору), — помилка, а не число ПОТОЧНОГО періоду.
        if (node.PeriodOffset != 0)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var period = context.Period;
        return node.Property.ToUpperInvariant() switch
        {
            "DAYS" => ExpressionValue.Number(period.Days),
            "HOURS" => ExpressionValue.Number(period.Hours),
            "SECONDS" => ExpressionValue.Number(period.Seconds),
            "START" => ExpressionValue.Date(period.Start.ToDateTime(TimeOnly.MinValue)),
            "END" => ExpressionValue.Date(period.End.ToDateTime(TimeOnly.MinValue)),
            "YEAR" => ExpressionValue.Number(period.Year),
            "SEQUENCE" => ExpressionValue.Number(period.Sequence),
            _ => ExpressionValue.Error(ExpressionErrors.BadValue),
        };
    }

    private static string AsText(ExpressionValue value)
        => value.Type switch
        {
            ExpressionValueType.Null => string.Empty,
            ExpressionValueType.Text => (string)value.Value!,
            // ⚠ Legacy-число — boxed double: `(decimal)` розпаковка кидала InvalidCastException (аудит L7-04).
            ExpressionValueType.Number => value.Value is double d
                ? d.ToString("R", CultureInfo.InvariantCulture)
                : ((decimal)value.Value!).ToString(CultureInfo.InvariantCulture),
            ExpressionValueType.Boolean => (bool)value.Value! ? "TRUE" : "FALSE",
            ExpressionValueType.Date => ((DateTime)value.Value!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => value.ErrorCode ?? string.Empty,
        };
}
