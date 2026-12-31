using System.Runtime.CompilerServices;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Parsing;

namespace Ecr.Expressions.Binding;

/// <summary>
/// Перевіряє сумісність одиниць. **Головна цінність механізму одиниць** —
/// саме ця перевірка: помилка ловиться до продуктиву, а не на звірці через
/// місяць (ФВ-16.7).
/// </summary>
public sealed class UnitChecker
{
    /// <summary>Виводить одиницю результату і перевіряє сумісність операндів.</summary>
    /// <param name="node">Вузол виразу.</param>
    /// <param name="context">Джерело одиниць.</param>
    /// <param name="diagnostics">Куди складати зауваження публікації.</param>
    /// <returns>Ідентифікатор одиниці результату або <c>null</c>, якщо вираз безрозмірний.</returns>
    /// <remarks>
    /// ✎ RT-21 (перевірка 20, FEATURE-REGISTRY-TABLES §5.5): одиниці полів
    /// довідника беруть участь у перевірках 9–10. <c>ROW.a.b</c> і
    /// <c>REGFIELD</c> мають одиницю останнього поля шляху, агрегати
    /// <c>REGSUM</c>/<c>REGAVG</c>/<c>REGMIN</c>/<c>REGMAX</c> — одиницю виразу
    /// <c>e</c>, <c>REGCOUNT</c> і пошук запису — безрозмірні. Без форм
    /// довідників (<see cref="IRegistryBindingContext.Registries"/>) поля
    /// безрозмірні, як і було до RT-21. Помилок шляху тут НЕ звітується —
    /// це робить <see cref="TypeChecker"/>, і друге зауваження на ту саму
    /// описку редактор показав би двічі.
    /// </remarks>
    public int? Check(AstNode node, IUnitContext context, List<ExpressionDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var ruleScope = context.RuleRegistryCode is { } rule && context.Registries is { } registries
            ? registries.FindRegistry(rule)
            : null;

        return Check(node, context, diagnostics, ruleScope);
    }

    private int? Check(AstNode node, IUnitContext context, List<ExpressionDiagnostic> diagnostics, RegistryShape? row)
    {
        // ⛔ L7-01: лівий гребінь ланцюга — рекурсія глибиною в кількість ланок.
        if (!TraversalStackGuard.TryEnter(node, diagnostics))
        {
            return null;
        }

        switch (node)
        {
            case LiteralNode:
            case PeriodPropertyNode:
                // Літерал безрозмірний: `* 1000` не робить із тонн кілограми,
                // це робить CONVERT (D-74).
                return null;

            case CellReferenceNode reference:
                return context.GetReferenceUnit(reference);

            case SymbolReferenceNode { Kind: SymbolKind.Constant } constant:
                return context.GetConstantUnit(constant.Name);

            case SymbolReferenceNode { Kind: SymbolKind.Formula } formula:
                return context.GetFormulaUnit(formula.Name);

            case SymbolReferenceNode:
                return null;

            case RowFieldNode rowField:
                return row is not null && context.Registries is { } registries
                    ? FieldOf(registries, row, rowField.Path)?.UnitId
                    : null;

            case UnaryNode unary:
                return Check(unary.Operand, context, diagnostics, row);

            case ConditionalNode conditional:
                return Same(
                    Check(conditional.WhenTrue, context, diagnostics, row),
                    Check(conditional.WhenFalse, context, diagnostics, row),
                    node, context, diagnostics,
                    "expr.unit.branchesDiffer", "The branches of a condition must be in the same unit.");

            case BinaryNode binary:
                return CheckBinary(binary, context, diagnostics, row);

            case FunctionNode function:
                return CheckFunction(function, context, diagnostics, row);

            default:
                return null;
        }
    }

    private int? CheckBinary(
        BinaryNode node, IUnitContext context, List<ExpressionDiagnostic> diagnostics, RegistryShape? row)
    {
        var left = Check(node.Left, context, diagnostics, row);
        var right = Check(node.Right, context, diagnostics, row);

        switch (node.Operator)
        {
            case BinaryOperator.Add:
            case BinaryOperator.Subtract:
                // ⚠ Неявних конверсій не буває (D-74). Тонни плюс кілограми —
                // це не «приблизно правильно», це число, помножене на тисячу.
                return Same(left, right, node, context, diagnostics,
                    "expr.unit.addNeedsConvert", "Adding values in different units needs an explicit CONVERT.");

            case BinaryOperator.Multiply:
            {
                if (left is null || right is null)
                {
                    // ⛔ FP-4 (прохід «від першого обличчя» 2026-10-11, P2): `null` має ДВА сенси.
                    // Літерал і безрозмірна колонка — справді безрозмірні, `x * 1000` лишає одиницю
                    // x. А аргумент методології `@x` — одиниця НЕВІДОМА (вона в колонці, до якої
                    // версію прив'язано): `@fuel * CST.EF` не має одиниці коефіцієнта, це «не
                    // судиться». Раніше результат брав одиницю коефіцієнта й зіставлявся з
                    // оголошеним виходом — паливо (т) × коефіцієнт (т/т) відхилялося як «різні
                    // розмірності», і публікація проходила лише з коефіцієнтом, оголошеним у «т».
                    if ((left is null && HasUnknownUnit(node.Left))
                        || (right is null && HasUnknownUnit(node.Right)))
                    {
                        return null;
                    }

                    return left ?? right;
                }

                // Добуток двох розмірних величин дає похідну одиницю; якщо
                // такої в довіднику немає, її не можна вигадати.
                Report(diagnostics, node,
                    "expr.unit.productUndeclared", null,
                    "The product of two dimensioned quantities has no declared unit.");
                return null;
            }

            case BinaryOperator.Divide:
            {
                if (right is null)
                {
                    // FP-4: ділення на аргумент з невідомою одиницею — результат теж невідомий.
                    return HasUnknownUnit(node.Right) ? null : left;
                }

                if (left is null)
                {
                    Report(diagnostics, node,
                        "expr.unit.inverseUndeclared", null,
                        "Dividing a dimensionless value by a dimensioned one has no declared unit.");
                    return null;
                }

                var derived = context.FindDerived(left.Value, right.Value);
                if (derived is null)
                {
                    Report(diagnostics, node,
                        "expr.unit.derivedMissing", null,
                        "The unit catalogue (uom.Unit) has no derived unit for this division.");
                }

                return derived;
            }

            case BinaryOperator.Less:
            case BinaryOperator.LessOrEqual:
            case BinaryOperator.Greater:
            case BinaryOperator.GreaterOrEqual:
                Same(left, right, node, context, diagnostics,
                    "expr.unit.compareNeedsConvert", "Comparing values in different units needs an explicit CONVERT.");
                return null;

            default:
                return null;
        }
    }

    private int? CheckFunction(
        FunctionNode node, IUnitContext context, List<ExpressionDiagnostic> diagnostics, RegistryShape? row)
    {
        var upper = node.Name.ToUpperInvariant();

        if (RegistryForms.RowScopeNames.Contains(upper))
        {
            return CheckRegistryScan(node, upper, context, diagnostics, row);
        }

        var units = node.Arguments.Select(a => Check(a, context, diagnostics, row)).ToList();

        switch (upper)
        {
            case RegistryForms.Field:
                return RegistryFieldUnit(node, context, row);

            case RegistryForms.Find:
                return null;

            case "SUM" or "AVERAGE" or "MIN" or "MAX" or "PRODUCT" or "SUMIF":
            {
                // ⛔ Колонка з одиницею НА РЯДОК (ФВ-16.8, D-87): підсумувати її
                // без CONVERT не можна взагалі. Тут навіть немає двох одиниць,
                // які видно у виразі, — одиниця лежить у кожній комірці, і
                // SUM склав би тонни з кілограмами, не давши жодного натяку.
                foreach (var argument in node.Arguments)
                {
                    if (HasRowScopedUnit(argument, context))
                    {
                        Report(diagnostics, node,
                            "expr.unit.rowScopedAggregate", null,
                            "Aggregating a column with a per-row unit needs an explicit CONVERT to a common unit.");
                    }
                }

                // Агрегація різних одиниць — той самий D-74, лише розмазаний
                // по діапазону: одна комірка в кілограмах усередині тонн дає
                // підсумок, який виглядає правдоподібно.
                int? result = null;
                foreach (var unit in units.Where(u => u is not null))
                {
                    result = result is null
                        ? unit
                        : Same(result, unit, node, context, diagnostics,
                            "expr.unit.aggregateNeedsConvert", "Aggregating values in different units needs an explicit CONVERT.");
                }

                return result;
            }

            case "ROUND" or "ABS" or "IFABSENT":
                return units.Count > 0 ? units[0] : null;

            case "CONVERT":
                return CheckConvert(node, context, diagnostics);

            default:
                return null;
        }
    }

    /// <summary>
    /// <c>REGONE</c> і агрегати: <c>f</c> і <c>e</c> — в області рядка довідника
    /// з першого аргументу; внутрішній <c>ROW</c> затіняє зовнішній (§5.2).
    /// </summary>
    private int? CheckRegistryScan(
        FunctionNode node, string upper, IUnitContext context, List<ExpressionDiagnostic> diagnostics, RegistryShape? row)
    {
        var arguments = node.Arguments;
        if (arguments.Count == 0)
        {
            return null;
        }

        Check(arguments[0], context, diagnostics, row);

        var inner = ReferenceResolver.RegistryCodeLiteral(arguments[0]) is { } code && context.Registries is { } registries
            ? registries.FindRegistry(code)
            : null;

        int? value = null;
        for (var i = 1; i < arguments.Count; i++)
        {
            var unit = Check(arguments[i], context, diagnostics, inner);
            if (i == 2)
            {
                value = unit;
            }
        }

        // Сума, середнє, мінімум і максимум мають одиницю того, що
        // агрегують; кількість рядків і знайдений запис — безрозмірні.
        return upper is RegistryForms.Sum or RegistryForms.Average or RegistryForms.Minimum or RegistryForms.Maximum
            ? value
            : null;
    }

    /// <summary>Одиниця <c>REGFIELD(entry, 'p')</c> — останнього поля шляху.</summary>
    private static int? RegistryFieldUnit(FunctionNode node, IUnitContext context, RegistryShape? row)
    {
        if (node.Arguments.Count != 2
            || context.Registries is not { } registries
            || node.Arguments[1] is not LiteralNode { Value: string path }
            || EntryRegistry(node.Arguments[0], context, registries, row) is not { } code
            || registries.FindRegistry(code) is not { } shape)
        {
            return null;
        }

        return FieldOf(registries, shape, path.Split('.'))?.UnitId;
    }

    /// <summary>
    /// Довідник запису, який статично дає вузол; <c>null</c> — вузол не є
    /// <c>EntryRef</c> або його довідник невідомий.
    /// </summary>
    /// <remarks>
    /// ⚠ Та сама відповідь, що дає <see cref="TypeChecker"/> типом <c>EntryRef</c>,
    /// лише без діагностик: одиниці про помилку шляху не звітують.
    /// </remarks>
    private static string? EntryRegistry(
        AstNode node, IUnitContext context, IRegistryShapeSource registries, RegistryShape? row)
    {
        // ⛔ L7-01: лівий гребінь ланцюга — рекурсія глибиною в кількість ланок.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        switch (node)
        {
            case FunctionNode function when function.Arguments.Count > 0
                                            && (function.Name.Equals(RegistryForms.Find, StringComparison.OrdinalIgnoreCase)
                                                || function.Name.Equals(RegistryForms.One, StringComparison.OrdinalIgnoreCase)):
                return ReferenceResolver.RegistryCodeLiteral(function.Arguments[0]);

            case FunctionNode function when function.Arguments.Count == 2
                                            && function.Name.Equals(RegistryForms.Field, StringComparison.OrdinalIgnoreCase)
                                            && function.Arguments[1] is LiteralNode { Value: string path }
                                            && EntryRegistry(function.Arguments[0], context, registries, row) is { } code
                                            && registries.FindRegistry(code) is { } shape:
                return LookupTarget(FieldOf(registries, shape, path.Split('.')));

            case RowFieldNode rowField when row is not null:
                return LookupTarget(FieldOf(registries, row, rowField.Path));

            case ThisNode:
                return context.RuleRegistryCode;

            case CellReferenceNode reference:
                return context.GetReferenceRegistry(reference);

            case SymbolReferenceNode { Kind: SymbolKind.Argument } argument:
                return context.GetArgumentRegistry(argument.Name);

            case SymbolReferenceNode { Kind: SymbolKind.Formula } formula:
                return context.GetFormulaRegistry(formula.Name);

            default:
                return null;
        }
    }

    private static string? LookupTarget(RegistryFieldShape? field)
        => field is { DataType: Domain.Enums.CellDataType.Lookup } ? field.LookupRegistryCode : null;

    /// <summary>Поле в кінці шляху; <c>null</c> — шлях не проходить (зауваження — справа <see cref="TypeChecker"/>).</summary>
    private static RegistryFieldShape? FieldOf(IRegistryShapeSource registries, RegistryShape registry, IReadOnlyList<string> path)
        => ReferenceResolver.ResolveRegistryPath(registries, registry, path, _ => (0, 0), diagnostics: null);

    /// <summary>Одиниця результату <c>CONVERT(значення, 'з', 'у')</c>.</summary>
    /// <remarks>
    /// ⚠ Це ЄДИНЕ місце, де одиниця змінюється (D-74). Саме тому код цільової
    /// одиниці резолвиться тут, а не тлумачиться як рядковий літерал: інакше
    /// <c>CONVERT(x, 'kg', 'g')</c> лишався б безрозмірним, і наступне
    /// додавання до грамів проходило б перевірку випадково.
    /// </remarks>
    private static int? CheckConvert(
        FunctionNode node, IUnitContext context, List<ExpressionDiagnostic> diagnostics)
    {
        if (node.Arguments.Count < 3)
        {
            Report(diagnostics, node,
                "expr.unit.convertArity", null,
                "CONVERT takes three arguments: the value, the source unit and the target unit.");
            return null;
        }

        // ⚠ ЦІЛЬОВА одиниця мусить бути літералом — і саме вона робить
        // перевірку можливою: результат виразу має оголошену одиницю, яку
        // видно при публікації. Обчислювана ціль означала б, що одиниця
        // результату відома лише в рантаймі, тобто не перевіряється взагалі.
        var to = UnitCode(node.Arguments[2]);
        if (to is null)
        {
            Report(diagnostics, node,
                "expr.unit.convertTargetLiteral", null,
                "The target unit of CONVERT must be a literal, not an expression: otherwise the unit of "
                + "the result is unknown until run time.");
            return null;
        }

        var target = context.ResolveUnitByCode(to);
        if (target is null)
        {
            Report(diagnostics, node,
                "expr.unit.unknownUnit", DiagnosticParams.Of(("unit", to)),
                $"Unit \"{to}\" does not exist in the unit catalogue (uom.Unit).");
            return null;
        }

        // ⚠ ВИХІДНА одиниця може бути посиланням на колонку `DataType = Unit`
        // (ФВ-16.8): саме так фікстура пише `CONVERT([Amount], [AmountUnit],
        // 'kg')`. Розмірність такого джерела при публікації невідома — її
        // звіряє рантайм, а тут вимагати літерал означало б заборонити
        // єдиний легальний спосіб звести одиницю на рядок до спільної.
        var from = UnitCode(node.Arguments[1]);
        if (from is null)
        {
            if (node.Arguments[1] is not CellReferenceNode)
            {
                Report(diagnostics, node,
                    "expr.unit.convertSourceForm", null,
                    "The source unit of CONVERT is a literal or a reference to a unit column.");
            }

            return target;
        }

        var source = context.ResolveUnitByCode(from);
        if (source is null)
        {
            Report(diagnostics, node,
                "expr.unit.unknownUnit", DiagnosticParams.Of(("unit", from)),
                $"Unit \"{from}\" does not exist in the unit catalogue (uom.Unit).");
            return null;
        }

        // ⛔ Різні розмірності — відмова, а не спроба «через базу»: саме тут
        // щільність не стає конверсією (ФВ-16.3, ФВ-16.5).
        if (context.GetDimension(source.Value) != context.GetDimension(target.Value))
        {
            Report(diagnostics, node,
                "expr.unit.convertDimensions", DiagnosticParams.Of(("from", from), ("to", to)),
                $"CONVERT from \"{from}\" to \"{to}\" is impossible: the dimensions differ. "
                + "That needs a context coefficient, which belongs to a methodology.");
            return null;
        }

        return target;
    }

    /// <summary>Код одиниці з літерала; <c>null</c> — це не літерал.</summary>
    private static string? UnitCode(AstNode node)
        => node is LiteralNode { Value: string code } ? code : null;

    /// <summary>
    /// Чи має піддерево НЕВІДОМУ одиницю: містить аргумент методології (<c>@x</c>), одиницю якого
    /// знає лише колонка прив'язки (FP-4). Відрізняється від «безрозмірного» (літерал, колонка без
    /// одиниці), який у добутку одиницю співмножника зберігає.
    /// </summary>
    /// <remarks>
    /// Обхід зупиняється на <c>CONVERT</c>: його результат має оголошену цільову одиницю.
    /// </remarks>
    private static bool HasUnknownUnit(AstNode node)
    {
        // ⛔ L7-01: окремий від Check рекурсивний спуск по тому самому піддереву.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        return node switch
        {
            SymbolReferenceNode { Kind: SymbolKind.Argument } => true,
            FunctionNode f when f.Name.Equals("CONVERT", StringComparison.OrdinalIgnoreCase) => false,
            FunctionNode f => f.Arguments.Any(HasUnknownUnit),
            BinaryNode b => HasUnknownUnit(b.Left) || HasUnknownUnit(b.Right),
            UnaryNode u => HasUnknownUnit(u.Operand),
            ConditionalNode c => HasUnknownUnit(c.WhenTrue) || HasUnknownUnit(c.WhenFalse),
            _ => false,
        };
    }

    /// <summary>
    /// Чи містить піддерево посилання на колонку з одиницею на рядок, яку не
    /// привели <c>CONVERT</c>-ом.
    /// </summary>
    /// <remarks>
    /// Обхід зупиняється на <c>CONVERT</c>: усе, що під ним, уже приведено до
    /// однієї одиниці, і саме заради цього конверсія й написана.
    /// </remarks>
    private static bool HasRowScopedUnit(AstNode node, IUnitContext context)
    {
        // ⛔ L7-01: окремий від Check рекурсивний спуск по тому самому піддереву.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        return node switch
        {
            FunctionNode f when f.Name.Equals("CONVERT", StringComparison.OrdinalIgnoreCase) => false,
            CellReferenceNode reference => context.IsRowScopedUnit(reference),
            FunctionNode f => f.Arguments.Any(a => HasRowScopedUnit(a, context)),
            BinaryNode b => HasRowScopedUnit(b.Left, context) || HasRowScopedUnit(b.Right, context),
            UnaryNode u => HasRowScopedUnit(u.Operand, context),
            ConditionalNode c => HasRowScopedUnit(c.WhenTrue, context)
                                 || HasRowScopedUnit(c.WhenFalse, context),
            _ => false,
        };
    }

    private static int? Same(
        int? left,
        int? right,
        AstNode node,
        IUnitContext context,
        List<ExpressionDiagnostic> diagnostics,
        string messageKey,
        string message)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null || left == right)
        {
            return left;
        }

        var leftDimension = context.GetDimension(left.Value);
        var rightDimension = context.GetDimension(right.Value);

        if (leftDimension == rightDimension)
        {
            Report(diagnostics, node, messageKey, null, message);
        }
        else
        {
            Report(diagnostics, node,
                "expr.unit.dimensionMismatch", null,
                "The operands have different dimensions: no conversion between them is possible at all.");
        }

        return left;
    }

    private static void Report(
        List<ExpressionDiagnostic> diagnostics,
        AstNode node,
        string messageKey,
        IReadOnlyDictionary<string, string>? messageParams,
        string message)
        => diagnostics.Add(new ExpressionDiagnostic(
            ExpressionErrors.UnitMismatch, message, node.Position, 1, messageKey, messageParams));
}

/// <summary>Джерело одиниць.</summary>
/// <remarks>
/// ✎ RT-21: успадковує <see cref="IRegistryBindingContext"/> — одиниці полів
/// довідника (перевірка 20) приходять із тих самих форм, що й типи.
/// </remarks>
public interface IUnitContext : IRegistryBindingContext
{
    /// <summary>Одиниця посилання з дерева виразу; <c>null</c> — безрозмірне.</summary>
    public int? GetReferenceUnit(CellReferenceNode reference);

    /// <summary>Одиниця колонки; <c>null</c> — безрозмірна.</summary>
    public int? GetColumnUnit(int tableDefId, int columnDefId);

    /// <summary>Одиниця константи методології.</summary>
    public int? GetConstantUnit(string code);

    /// <summary>Оголошена одиниця результату формули методології (<c>!Code</c>); <c>null</c> — безрозмірна або невідома.</summary>
    /// <remarks>
    /// ⚠ Типово <c>null</c>: у діалекті шаблону <c>!Code</c> немає, і його
    /// джерела одиниць (<c>SnapshotUnitContext</c>) про формули методологій не
    /// знають. Джерело методології (ФВ-16.6) бере одиницю з <c>OutputUnitId</c>.
    /// </remarks>
    public int? GetFormulaUnit(string code) => null;

    /// <summary>Розмірність одиниці.</summary>
    public byte GetDimension(int unitId);

    /// <summary>Шукає похідну одиницю за чисельником і знаменником.</summary>
    public int? FindDerived(int numeratorUnitId, int denominatorUnitId);

    /// <summary>Одиниця за кодом із <c>CONVERT</c>; <c>null</c> — такої немає.</summary>
    public int? ResolveUnitByCode(string code);

    /// <summary>
    /// Чи задається одиниця цього посилання **на рядок**
    /// (<c>ColumnDef.DataType = Unit</c>, ФВ-16.8).
    /// </summary>
    /// <remarks>
    /// Окреме питання від <see cref="GetReferenceUnit"/>: там відповідь «яка
    /// одиниця», тут — «чи є вона взагалі однією». Для такої колонки перша
    /// відповідь не існує, і <c>null</c> у ній означав би «безрозмірна» —
    /// рівно навпаки до дійсності.
    /// </remarks>
    public bool IsRowScopedUnit(CellReferenceNode reference);
}
