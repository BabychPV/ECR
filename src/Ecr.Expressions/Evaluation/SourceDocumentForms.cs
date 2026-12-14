using Ecr.Expressions.Ast;

namespace Ecr.Expressions.Evaluation;

/// <summary>
/// ✎ hse400-direct-ref P1 (людина 30.11: «ми маємо брати на пряму з документу!!», P-1130-HSE400-DIRECT; AC-5/AC-6):
/// <c>DOCVALUE('HSE400', table, row)</c> — значення документа-джерела ТОГО САМОГО проєкту, що й документ, який рахується.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ У формулі немає ні року, ні документа, ні проєкту (AC-5): рік — рік періоду, що рахується; місяць — <c>MonthNumber</c>
/// колонки формули, якщо це місячна колонка (<see cref="IEvaluationContext.SourceMonth"/>), інакше місяць періоду, коли
/// період — один місяць; проєкт — проєкт документа прогону (його знає лише підготовлений
/// <see cref="IEvaluationContext.SourceDocuments"/>). Тож той самий шаблон Land у проєкті 2027 бере HSE400 свого проєкту
/// за 2027 рік без жодної правки формул.
/// </para>
/// <para>
/// Одна реалізація на обидва діалекти (шаблон — <c>FunctionRegistry</c>, методологія й скрипти — <c>DialectCatalog</c>):
/// аргументи вже обчислені, тож це звичайна функція каталогу, не спецформа.
/// </para>
/// <para>
/// ⚠ Відповіді: помилка аргументу — вона сама; <c>null</c>-аргумент — <c>null</c>; немає проєкту (прогін без документа:
/// тест-кейс, симуляція), немає документа-джерела в проєкті за рік, немає місяця — <c>null</c> з причиною
/// (<see cref="Explain"/>, AC-4/AC-10); документ є, а значення немає — <c>#N/A</c>, як давав <c>REGFIND</c> складу (паритет).
/// </para>
/// <para>
/// ⛔ Жодного звернення до БД: дані — лише з підготовленого до обчислення <see cref="ISourceDocumentLookup"/>.
/// </para>
/// </remarks>
public static class SourceDocumentForms
{
    /// <summary>Ім'я функції — одне написання для каталогів, обчислення, класифікатора й сканерів.</summary>
    public const string Name = "DOCVALUE";

    /// <summary>Обчислює <c>DOCVALUE(template, table, row)</c>.</summary>
    /// <param name="args">Обчислені аргументи.</param>
    /// <param name="context">Контекст обчислення: період, місяць колонки, підготовлені значення джерела.</param>
    /// <returns>Число; <c>null</c> — даних немає (причина — <see cref="Explain"/>); <c>#N/A</c> — значення немає в документі.</returns>
    public static ExpressionValue Invoke(IReadOnlyList<ExpressionValue> args, IEvaluationContext context)
        => Explain(args, context).Value;

    /// <summary>Те саме, що <see cref="Invoke"/>, разом із причиною порожньої відповіді.</summary>
    /// <param name="args">Обчислені аргументи.</param>
    /// <param name="context">Контекст обчислення.</param>
    /// <returns>Значення і причина; причина <c>null</c> — значення знайдено або відповідь — помилка аргументу.</returns>
    public static (ExpressionValue Value, SourceDocumentMiss? Miss) Explain(
        IReadOnlyList<ExpressionValue> args, IEvaluationContext context)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);

        if (args.Count != 3)
        {
            return (ExpressionValue.Error(ExpressionErrors.BadValue), null);
        }

        foreach (var arg in args)
        {
            if (arg.IsError)
            {
                return (arg, null);
            }
        }

        foreach (var arg in args)
        {
            if (arg.IsNull)
            {
                return (ExpressionValue.Null, null);
            }
        }

        if (args.Any(a => a.Type != ExpressionValueType.Text || string.IsNullOrWhiteSpace((string)a.Value!)))
        {
            return (ExpressionValue.Error(ExpressionErrors.BadValue), null);
        }

        var template = (string)args[0].Value!;
        var table = (string)args[1].Value!;
        var row = (string)args[2].Value!;

        // AC-10: прогін без документа (тест-кейс, симуляція) — проєкту немає, джерела взяти нізвідки.
        if (context.SourceDocuments is not { } source)
        {
            return (ExpressionValue.Null, SourceDocumentMiss.NoProject);
        }

        if ((context.SourceMonth ?? MonthOfPeriod(context.Period)) is not { } month)
        {
            source.Note(template, SourceDocumentMiss.NoMonth);
            return (ExpressionValue.Null, SourceDocumentMiss.NoMonth);
        }

        var read = source.Read(template, context.Period.Year, month, table, row);
        if (read.Value is { } value)
        {
            return (ExpressionValue.Number(value), null);
        }

        var miss = read.Miss ?? SourceDocumentMiss.NoValue;
        if (miss == SourceDocumentMiss.NoValue)
        {
            return (ExpressionValue.Error(ExpressionErrors.NotAvailable), miss);
        }

        source.Note(template, miss);
        return (ExpressionValue.Null, miss);
    }

    /// <summary>Місяць періоду, коли період — рівно один календарний місяць; інакше <c>null</c> (річний період).</summary>
    /// <param name="period">Період, що рахується.</param>
    public static int? MonthOfPeriod(PeriodContext period)
    {
        ArgumentNullException.ThrowIfNull(period);

        return period.Start.Year == period.End.Year && period.Start.Month == period.End.Month ? period.Start.Month : null;
    }

    /// <summary>Чи кличе вираз <c>DOCVALUE</c> (будь-де в дереві).</summary>
    /// <param name="root">Корінь розібраного виразу.</param>
    public static bool Uses(AstNode? root) => root is not null && Calls(root).Any();

    /// <summary>Коди шаблонів-джерел із літералів першого аргументу <c>DOCVALUE</c> (без повторів, без регістру).</summary>
    /// <param name="root">Корінь розібраного виразу.</param>
    public static IEnumerable<string> TemplateCodes(AstNode? root)
        => root is null
            ? []
            : Calls(root)
                .Select(c => c.Arguments.Count > 0 && c.Arguments[0] is LiteralNode { Value: string code } ? code : null)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Груба текстова ознака без розбору (як <c>SHEETNAME</c>): хибне «так» коштує одного зайвого розбору.</summary>
    /// <param name="expression">Текст виразу.</param>
    public static bool MayUse(string? expression)
        => expression is not null && expression.Contains(Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Усі виклики <c>DOCVALUE</c> у дереві; обхід явним стеком (лівий гребінь довгого ланцюга, L7-01).</summary>
    internal static IEnumerable<FunctionNode> Calls(AstNode root)
    {
        var pending = new Stack<AstNode>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case FunctionNode function:
                    if (string.Equals(function.Name, Name, StringComparison.OrdinalIgnoreCase))
                    {
                        yield return function;
                    }

                    foreach (var argument in function.Arguments)
                    {
                        pending.Push(argument);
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

                case CellReferenceNode { Row: RowSelector.Predicate predicate }:
                    pending.Push(predicate.Condition);
                    break;
            }
        }
    }
}

/// <summary>Чому <c>DOCVALUE</c> не дав числа.</summary>
public enum SourceDocumentMiss : byte
{
    /// <summary>Прогін без документа (тест-кейс, симуляція): проєкту немає (AC-10).</summary>
    NoProject = 1,

    /// <summary>У проєкті документа немає документа шаблону-джерела за рік (AC-4, P-1130-HSE400-NOSRC).</summary>
    NoSourceDocument = 2,

    /// <summary>Формула не в місячній колонці, а період — не місяць: місяця джерела немає.</summary>
    NoMonth = 3,

    /// <summary>Документ-джерело є, а значення (таблиця × рядок × місяць) у ньому немає — <c>#N/A</c>.</summary>
    NoValue = 4,
}

/// <summary>Результат читання значення документа-джерела.</summary>
/// <param name="Value">Значення; <c>null</c> — немає.</param>
/// <param name="Miss">Причина, коли значення немає.</param>
public readonly record struct SourceDocumentRead(decimal? Value, SourceDocumentMiss? Miss);

/// <summary>
/// Значення документів-джерел ПРОЄКТУ документа прогону, підготовлені до обчислення (синхронний діалект виразів).
/// </summary>
/// <remarks>
/// ⛔ Проєкт — властивість екземпляра, а не аргумент: екземпляр будує прогін для документа, що рахується
/// (<c>RecalculationService</c>, модулі методологій), і чужого проєкту він не бачить за побудовою.
/// </remarks>
public interface ISourceDocumentLookup
{
    /// <summary>Значення документа шаблону <paramref name="templateCode"/> за рік і місяць.</summary>
    /// <param name="templateCode">Код шаблону-джерела.</param>
    /// <param name="year">Рік періоду, що рахується.</param>
    /// <param name="month">Місяць, 1..12.</param>
    /// <param name="table">Код таблиці джерела (потік HSE400).</param>
    /// <param name="row">Показник (рядок) таблиці.</param>
    public SourceDocumentRead Read(string templateCode, int year, int month, string table, string row);

    /// <summary>Записує причину порожньої відповіді (для проблем документа й журналу прогону).</summary>
    /// <param name="templateCode">Шаблон-джерело.</param>
    /// <param name="miss">Причина.</param>
    public void Note(string templateCode, SourceDocumentMiss miss)
    {
    }
}
