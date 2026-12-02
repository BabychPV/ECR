// src/Ecr.Application/Calculations/RowExclusion/ScriptRowActivity.cs
using Ecr.Application.Ports;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.RowExclusion;

/// <summary>
/// ✎ R3 F1: ЄДИНЕ обчислення речень <c>rows from … where … active when …</c> скрипта для рядка — його кличуть і прогін
/// (<c>ScriptRowSelector</c>: розрахунок, перегляд скрипта, паритет), і <see cref="RowExclusionProvider"/> (обов'язкові входи,
/// ворота, подання, покриття). Семантика — та сама, що була в <c>ScriptRowSelector.MatchAsync</c> до F1, без змін.
/// </summary>
public static class ScriptRowActivity
{
    /// <summary>Речення скрипта, що стосуються таблиці.</summary>
    /// <param name="script">Скомпільований скрипт.</param>
    /// <param name="tableCode">Код таблиці (без регістру).</param>
    /// <param name="templateCode">Код шаблону таблиці; <c>null</c> — невідомий (речення з шаблоном тоді не збігаються).</param>
    public static IReadOnlyList<RowsClause> ClausesFor(CompiledScript script, string tableCode, string? templateCode)
    {
        ArgumentNullException.ThrowIfNull(script);
        return ClausesFor(script.Rows, tableCode, templateCode);
    }

    /// <summary>Те саме над реченнями скрипта.</summary>
    /// <param name="rows">Речення <c>rows</c> скрипта.</param>
    /// <param name="tableCode">Код таблиці (без регістру).</param>
    /// <param name="templateCode">Код шаблону таблиці; <c>null</c> — невідомий.</param>
    public static IReadOnlyList<RowsClause> ClausesFor(IEnumerable<RowsClause> rows, string tableCode, string? templateCode)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return [.. rows
            .Where(c => c.Tables.Any(t =>
                string.Equals(t.TableCode, tableCode, StringComparison.OrdinalIgnoreCase)
                && (t.TemplateCode is null
                    || string.Equals(t.TemplateCode, templateCode, StringComparison.OrdinalIgnoreCase))))];
    }

    /// <summary>Чи якесь речення називає таблицю з кодом шаблону (тоді викликачу потрібен код шаблону).</summary>
    /// <param name="script">Скомпільований скрипт.</param>
    public static bool NeedsTemplateCode(CompiledScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return script.Rows.Any(c => c.Tables.Any(t => t.TemplateCode is not null));
    }

    /// <summary>Класифікує рядок реченнями таблиці.</summary>
    /// <param name="clauses">Речення таблиці (<c>ClausesFor</c>), непорожньо.</param>
    /// <param name="columnText">Текст колонки рядка за кодом; <c>null</c> — порожньо.</param>
    /// <param name="entryIdText">Текст Id запису за (довідник, код); <c>null</c> — запису немає.</param>
    /// <remarks>
    /// Спершу «активність» (речення, де вона хибна, робить рядок неактивним), потім «де». Речення без <c>active when</c>
    /// нікого не виключає; без <c>where</c> — збігаються всі активні. Перше речення, що збіглося, — рядок рахується.
    /// Неактивний — <see cref="RowExclusionOutcome.ExcludedEmpty"/>, якщо в умові активності, що спрацювала останньою,
    /// бодай одна колонка порожня; інакше <see cref="RowExclusionOutcome.ExcludedInactive"/>.
    /// </remarks>
    /// <param name="rowKey">
    /// Ключ рядка — значення <c>row.key</c> (B27-UX); <c>null</c> — невідомий (умова на ключ тоді хибна, як порожнє поле).
    /// </param>
    public static RowExclusionOutcome Classify(
        IReadOnlyList<RowsClause> clauses,
        Func<string, string?> columnText,
        Func<string, string, string?> entryIdText,
        string? rowKey = null)
    {
        ArgumentNullException.ThrowIfNull(clauses);
        ArgumentNullException.ThrowIfNull(columnText);
        ArgumentNullException.ThrowIfNull(entryIdText);

        // ✎ B27-UX: `row.key` — службова «колонка»: її текст — ключ рядка, а не комірка (інші колонки — як були).
        var cellText = columnText;
        columnText = column => MatchColumns.IsSpecial(column) ? rowKey : cellText(column);

        var isActive = true;
        MatchNode? failedActive = null;
        foreach (var clause in clauses)
        {
            if (clause.Active is { } active && !MatchEvaluator.Evaluate(active, columnText, entryIdText))
            {
                isActive = false;
                failedActive = active;
                continue;
            }

            isActive = true;
            if (clause.Where is null || MatchEvaluator.Evaluate(clause.Where, columnText, entryIdText))
            {
                return RowExclusionOutcome.Included;
            }
        }

        if (isActive)
        {
            return RowExclusionOutcome.NotMatched;
        }

        return ColumnsOf(failedActive!).Any(c => columnText(c) is null)
            ? RowExclusionOutcome.ExcludedEmpty
            : RowExclusionOutcome.ExcludedInactive;
    }

    /// <summary>
    /// ✎ integ-water-v3: чи рядок, якого скрипт не вибрав (<see cref="RowExclusionOutcome.NotMatched"/>), виключено ЯВНО за
    /// ідентичністю — «за задумом», а не «немає правила».
    /// </summary>
    /// <remarks>
    /// Так, якщо в КОЖНОМУ реченні, де рядок активний (і таке речення є), <c>where</c> має кон'юнкт верхнього рівня (через <c>&amp;&amp;</c>), що
    /// згадує ЛИШЕ <c>row.key</c> і для рядка хибний (напр. <c>where row.key != "S3_9"</c>). Умова, що змішує ключ з колонками
    /// (<c>row.key != "X" || row.Fuel == …</c>), або лише колонки — не виключення за ключем: рядок і далі «немає правила».
    /// </remarks>
    /// <param name="clauses">Речення таблиці (<c>ClausesFor</c>).</param>
    /// <param name="columnText">Текст колонки рядка за кодом; <c>null</c> — порожньо.</param>
    /// <param name="entryIdText">Текст Id запису за (довідник, код); <c>null</c> — запису немає.</param>
    /// <param name="rowKey">Ключ рядка (<c>row.key</c>).</param>
    public static bool ExcludedByKey(
        IReadOnlyList<RowsClause> clauses,
        Func<string, string?> columnText,
        Func<string, string, string?> entryIdText,
        string? rowKey)
    {
        ArgumentNullException.ThrowIfNull(clauses);
        ArgumentNullException.ThrowIfNull(columnText);
        ArgumentNullException.ThrowIfNull(entryIdText);

        var cellText = columnText;
        string? Text(string column) => MatchColumns.IsSpecial(column) ? rowKey : cellText(column);

        // ✎ R3: КОЖНЕ речення, де рядок активний, мусить відкинути його за ключем — інакше (`where row.key == "S3_9"` +
        // `where row.Fuel == "Gas"`) рядок, якого не взяло речення за колонкою, мовчки зник би з NoMatchingRule.
        var any = false;
        foreach (var clause in clauses)
        {
            if (clause.Active is { } active && !MatchEvaluator.Evaluate(active, Text, entryIdText))
            {
                continue;
            }

            if (clause.Where is null || !ConjunctsOf(clause.Where).Any(KeyOnlyAndFalse))
            {
                return false;
            }

            any = true;
        }

        return any;

        bool KeyOnlyAndFalse(MatchNode conjunct)
        {
            var columns = ColumnsOf(conjunct).ToList();
            return columns.Count > 0
                   && columns.TrueForAll(MatchColumns.IsSpecial)
                   && !MatchEvaluator.Evaluate(conjunct, Text, entryIdText);
        }
    }

    private static IEnumerable<MatchNode> ConjunctsOf(MatchNode node)
        => node is MatchAnd and ? ConjunctsOf(and.Left).Concat(ConjunctsOf(and.Right)) : [node];

    /// <summary>Коди колонок, які згадує умова.</summary>
    /// <param name="node">Умова; <c>null</c> — жодної.</param>
    public static IEnumerable<string> ColumnsOf(MatchNode? node)
        => node switch
        {
            MatchAnd and => ColumnsOf(and.Left).Concat(ColumnsOf(and.Right)),
            MatchOr or => ColumnsOf(or.Left).Concat(ColumnsOf(or.Right)),
            MatchNot not => ColumnsOf(not.Operand),
            MatchEquals eq => [eq.Column],
            MatchIn @in => [@in.Column],
            _ => [],
        };

    /// <summary>Записи довідників (<c>entry("ДОВІДНИК","КОД")</c>), які згадують умови речень.</summary>
    /// <param name="clauses">Речення.</param>
    public static IEnumerable<MatchValue.Entry> EntriesOf(IEnumerable<RowsClause> clauses)
        => clauses.SelectMany(c => EntriesOf(c.Where).Concat(EntriesOf(c.Active)));

    private static IEnumerable<MatchValue.Entry> EntriesOf(MatchNode? node)
        => node switch
        {
            MatchAnd and => EntriesOf(and.Left).Concat(EntriesOf(and.Right)),
            MatchOr or => EntriesOf(or.Left).Concat(EntriesOf(or.Right)),
            MatchNot not => EntriesOf(not.Operand),
            MatchEquals { Value: MatchValue.Entry e } => [e],
            MatchIn @in => @in.Values.OfType<MatchValue.Entry>(),
            _ => [],
        };
}

