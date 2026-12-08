using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Domain.Enums;
using Ecr.Scripting.Parsing;
using Ecr.Scripting.Syntax;

namespace Ecr.Scripting.Optimization;

/// <summary>Коди правил оптимізатора (у звіті й у <see cref="ScriptOptimizeOptions.Rules"/>).</summary>
public static class ScriptOptimizationRules
{
    /// <summary>Спільні умови <c>where</c>/<c>active when</c> винесено, повтори значень — у <c>in (…)</c>.</summary>
    public const string WhereFactor = "where-factor";

    /// <summary>Невикористану константу прибрано.</summary>
    public const string ConstUnused = "const-unused";

    /// <summary>Згенеровану скалярну константу (<c>k12_…</c>) підставлено літералом.</summary>
    public const string ConstInline = "const-inline";

    /// <summary>
    /// Повторний вираз обчислюється один раз (<c>var</c>) або береться з наявного <c>var</c>. ⚠ НЕ в <see cref="Default"/>:
    /// доказ паритету на копії (optimize-parity, 08.12) показав, що це змінює ПРОБЛЕМИ рядка, хоч значення ті самі —
    /// (1) винесений <c>var</c>, що падає (<c>#ARG</c>/<c>#N/A</c>), додає крок у <c>StepError.FailedSteps</c> і знімає
    /// <c>AllMissingArgument</c>; (2) заміна <c>SubstanceCategory</c> на рівний їй <c>var</c> змінює речовину значення.
    /// Лише явним <see cref="ScriptOptimizeOptions.Rules"/>.
    /// </summary>
    public const string RepeatedExpression = "repeated-expression";

    /// <summary>Усі правила.</summary>
    public static IReadOnlyList<string> All { get; } = [WhereFactor, ConstUnused, ConstInline, RepeatedExpression];

    /// <summary>Правила за замовчуванням — ті, паритет яких доведено (без <see cref="RepeatedExpression"/>).</summary>
    public static IReadOnlyList<string> Default { get; } = [WhereFactor, ConstUnused, ConstInline];
}

/// <summary>
/// ⚠ Лише для перевірки, що доказ паритету ловить зламане правило: навмисна вада одного правила.
/// </summary>
public enum ScriptOptimizerMutation : byte
{
    /// <summary>Без вади.</summary>
    None = 0,

    /// <summary><c>where-factor</c>: <c>in (…)</c> губить останнє значення.</summary>
    WhereFactorDropsValue = 1,

    /// <summary><c>const-inline</c>: вбудоване число (і число згенерованої константи з одиницею, що лишається) — на розряд інше.</summary>
    ConstInlineAltersNumber = 2,

    /// <summary><c>repeated-expression</c>: виносить і вираз, що обчислюється лише в гілці (порушує умову безумовності).</summary>
    RepeatedExpressionIgnoresBranches = 3,
}

/// <summary>Параметри оптимізатора.</summary>
/// <param name="NumericMode">Числовий режим версії: у <c>Legacy</c> підвираз, що може дати <c>NaN</c>/<c>±∞</c>, у <c>var</c> не виноситься.</param>
/// <param name="IsLibrary">Бібліотека: константи — її експорт, їх не чіпаємо.</param>
/// <param name="Rules">Які правила застосовувати; <c>null</c> — <see cref="ScriptOptimizationRules.Default"/>.</param>
/// <param name="Mutation">⚠ Лише для тесту перевірки паритету.</param>
public sealed record ScriptOptimizeOptions(
    NumericMode NumericMode,
    bool IsLibrary = false,
    IReadOnlySet<string>? Rules = null,
    ScriptOptimizerMutation Mutation = ScriptOptimizerMutation.None);

/// <summary>Одне застосування правила.</summary>
/// <param name="Rule">Код правила.</param>
/// <param name="Line">Рядок у ВИХІДНОМУ для цього кроку тексті.</param>
/// <param name="Detail">Що саме зроблено.</param>
public sealed record ScriptRewrite(string Rule, int Line, string Detail);

/// <summary>Результат оптимізації.</summary>
/// <param name="Text">Новий текст (або вихідний, якщо нічого не змінено чи оптимізацію відхилено).</param>
/// <param name="Rewrites">Застосовані переписування в порядку застосування.</param>
/// <param name="Refused">Причина відмови (текст не розібрався / новий текст дав інші діагностики); <c>null</c> — немає.</param>
public sealed record ScriptOptimizeResult(string Text, IReadOnlyList<ScriptRewrite> Rewrites, string? Refused)
{
    /// <summary>Чи змінено текст.</summary>
    public bool Changed => Rewrites.Count > 0 && Refused is null;
}

/// <summary>
/// Переписує текст скрипта методології в оптимальнішу форму, НЕ змінюючи жодного результату: вибір рядків, значення виходів
/// (до знаку й масштабу <c>decimal</c>), порожнечі, помилки й відхилення — ті самі на будь-якому рядку.
/// </summary>
/// <remarks>
/// Правила — лише ті, що зберігають зміст за побудовою рушія (обґрунтування — біля кожного правила):
/// <list type="bullet">
/// <item><see cref="ScriptOptimizationRules.WhereFactor"/> — <see cref="MatchFactoring"/>;</item>
/// <item><see cref="ScriptOptimizationRules.ConstUnused"/> — константа без жодного посилання;</item>
/// <item><see cref="ScriptOptimizationRules.ConstInline"/> — скаляр згенерованої константи <c>k&lt;n&gt;_…</c> = той самий
/// <c>ExpressionValue</c>, що й літерал (обидва — <c>decimal</c>/текст з того самого лексера); текст джерела копіюється дослівно;</item>
/// <item><see cref="ScriptOptimizationRules.RepeatedExpression"/> — чистий вираз, незмінний у межах рядка, що повторюється, обчислюється
/// один раз у <c>var</c> перед першим оператором, де він обчислюється БЕЗУМОВНО. У <c>Legacy</c> — лише вираз, що не може дати
/// <c>NaN</c>/<c>±∞</c> (<c>var</c> маскує їх у нуль).</item>
/// </list>
/// Кожен крок перевіряється повторним розбором; наприкінці новий текст компілюється й мусить дати ті самі діагностики, що й вихідний.
/// Коментарі поза переписаними реченнями не зачіпаються.
/// </remarks>
public static partial class ScriptOptimizer
{
    /// <summary>Скільки разів щонайбільше застосовується правило повторних виразів (захист від зациклення).</summary>
    public const int MaxRepeatedExpressionSteps = 400;

    [GeneratedRegex(@"^k\d+_")]
    private static partial Regex GeneratedConstName();

    [GeneratedRegex(@"^Shared(\d+)_\z")]
    private static partial Regex SharedName();

    /// <summary>Оптимізує текст.</summary>
    /// <param name="text">Текст скрипта.</param>
    /// <param name="options">Параметри.</param>
    public static ScriptOptimizeResult Optimize(string text, ScriptOptimizeOptions options)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(options);

        // Кінці рядків: правила працюють з LF і вставляють LF. Текст лише з CRLF повертається з CRLF (усі LF → CRLF:
        // рядковий літерал не може містити розриву рядка — лексер видає unterminatedString, і такий текст не переписується,
        // тож поза літералами — це всі LF); змішані кінці рядків не переписуються зовсім. Тому текст причини відхилення
        // (SourceText умови reject) і решта тексту лишаються байт-у-байт тими самими там, де правило нічого не міняло.
        var original = text;
        var crlf = text.Contains("\r\n", StringComparison.Ordinal);
        if (crlf)
        {
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (text.Contains('\r', StringComparison.Ordinal)
                || original.Replace("\r\n", string.Empty, StringComparison.Ordinal).Contains('\n', StringComparison.Ordinal))
            {
                return new ScriptOptimizeResult(original, [], "mixed line endings");
            }
        }

        var rewrites = new List<ScriptRewrite>();
        if (Parse(text) is null)
        {
            return new ScriptOptimizeResult(original, [], "parse");
        }

        bool On(string rule) => options.Rules?.Contains(rule) ?? ScriptOptimizationRules.Default.Contains(rule);

        var current = text;
        if (On(ScriptOptimizationRules.WhereFactor))
        {
            current = WhereFactor(current, rewrites, options.Mutation == ScriptOptimizerMutation.WhereFactorDropsValue);
        }

        if (!options.IsLibrary && On(ScriptOptimizationRules.ConstUnused))
        {
            current = ConstUnused(current, rewrites);
        }

        if (!options.IsLibrary && On(ScriptOptimizationRules.ConstInline))
        {
            current = ConstInline(current, rewrites, options.Mutation == ScriptOptimizerMutation.ConstInlineAltersNumber);
        }

        if (On(ScriptOptimizationRules.RepeatedExpression))
        {
            for (var i = 0; i < MaxRepeatedExpressionSteps; i++)
            {
                var next = RepeatedExpression(current, options, rewrites);
                if (next is null)
                {
                    break;
                }

                current = next;
            }
        }

        if (rewrites.Count == 0)
        {
            return new ScriptOptimizeResult(original, [], null);
        }

        if (crlf)
        {
            current = current.Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        // Остання сторожа: ті самі діагностики компіляції (зазвичай жодної) — проти ВИХІДНОГО тексту.
        var compileOptions = new ScriptCompileOptions(options.NumericMode, options.IsLibrary);
        var before = ScriptCompiler.Compile(original, compileOptions);
        var after = ScriptCompiler.Compile(current, compileOptions);
        var codesBefore = string.Join(",", before.Diagnostics.Select(d => d.Code).Order(StringComparer.Ordinal));
        var codesAfter = string.Join(",", after.Diagnostics.Select(d => d.Code).Order(StringComparer.Ordinal));
        if (after.Script is null || codesBefore != codesAfter)
        {
            return new ScriptOptimizeResult(original, rewrites, "diagnostics: " + codesBefore + " → " + codesAfter);
        }

        return new ScriptOptimizeResult(current, rewrites, null);
    }

    /// <summary>
    /// Усі рядкові літерали тексту (вирази операторів і рядкові константи) — для генерації входів доказу:
    /// кожен літерал, з яким скрипт порівнює значення, має потрапити на вхід.
    /// </summary>
    /// <param name="text">Текст скрипту.</param>
    public static IReadOnlyList<string> StringLiterals(string text)
    {
        var program = Parse(text);
        if (program is null)
        {
            return [];
        }

        static IEnumerable<string> OfConst(ConstValueSyntax value)
            => value switch
            {
                ConstScalarSyntax { IsNumber: false, Value: string s } => [s],
                ConstMapSyntax m => m.Entries.SelectMany(e => OfConst(e.Value).Append(e.Key)),
                _ => [],
            };

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in program.Items)
        {
            switch (item)
            {
                case ConstSyntax c:
                    result.UnionWith(OfConst(c.Value));
                    break;
                case StatementSyntax s:
                    result.UnionWith(ScriptSyntax.SubtreeRoots(s).SelectMany(ScriptSyntax.AllNodes).OfType<StringExpr>().Select(x => x.Value));
                    break;
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Числові літерали тексту (у виразах операторів і скалярних константах; без значень мап) — пороги й множники, біля
    /// яких доказ подає межові входи.
    /// </summary>
    /// <param name="text">Текст скрипту.</param>
    public static IReadOnlyList<decimal> NumberLiterals(string text)
    {
        var program = Parse(text.Replace("\r\n", "\n", StringComparison.Ordinal));
        if (program is null)
        {
            return [];
        }

        var result = new HashSet<decimal>();
        foreach (var item in program.Items)
        {
            switch (item)
            {
                case ConstSyntax { Value: ConstScalarSyntax { IsNumber: true, Value: decimal d } }:
                    result.Add(d);
                    break;
                case StatementSyntax st:
                    result.UnionWith(ScriptSyntax.SubtreeRoots(st).SelectMany(ScriptSyntax.AllNodes).OfType<NumberExpr>().Select(x => x.Value));
                    break;
            }
        }

        return [.. result];
    }

    private static ProgramSyntax? Parse(string text)
    {
        var parsed = ScriptParser.Parse(text);
        return parsed.Aborted || parsed.Diagnostics.Count > 0 ? null : parsed.Program;
    }

    private static int LineOf(string text, int offset) => text.AsSpan(0, Math.Min(offset, text.Length)).Count('\n') + 1;

    // ───── where-factor ─────

    private static string WhereFactor(string text, List<ScriptRewrite> rewrites, bool mutation)
    {
        var program = Parse(text)!;
        var edits = new List<(int Start, int Length, string Text)>();
        foreach (var rows in program.Items.OfType<RowsSyntax>())
        {
            var source = text.Substring(rows.Span.Start, rows.Span.Length);
            if (source.Contains("//", StringComparison.Ordinal) || source.Contains("/*", StringComparison.Ordinal))
            {
                continue; // коментар усередині речення загубився б
            }

            var where = rows.Where is null ? null : MatchFactoring.Simplify(rows.Where, mutation);
            var active = rows.Active is null ? null : MatchFactoring.Simplify(rows.Active, mutation);
            if (where is null && active is null)
            {
                continue;
            }

            const string continuation = "\n       ";
            var sb = new StringBuilder("rows from ").Append(string.Join(", ", rows.Tables.Select(t => t.ToString())));
            if (rows.Where is { } w)
            {
                sb.Append("\n    where ").Append(MatchFactoring.Print(where ?? w, continuation));
            }

            if (rows.Active is { } a)
            {
                sb.Append("\n    active when ").Append(MatchFactoring.Print(active ?? a, continuation));
            }

            sb.Append(';');
            edits.Add((rows.Span.Start, rows.Span.Length, sb.ToString()));
            rewrites.Add(new ScriptRewrite(
                ScriptOptimizationRules.WhereFactor,
                LineOf(text, rows.Span.Start),
                string.Join(", ", rows.Tables.Select(t => t.ToString())) + (where is not null ? " where" : string.Empty) + (active is not null ? " active" : string.Empty)));
        }

        return Apply(text, edits);
    }

    // ───── константи ─────

    private static HashSet<string> ReferencedNames(ProgramSyntax program)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in program.Items)
        {
            IEnumerable<Expr> roots = item switch
            {
                FunctionSyntax f => [f.Body],
                RegistryAsOfSyntax r => [r.Date],
                StatementSyntax s => ScriptSyntax.SubtreeRoots(s),
                _ => [],
            };
            foreach (var root in roots)
            {
                names.UnionWith(ScriptSyntax.Names(root));
            }
        }

        return names;
    }

    private static string ConstUnused(string text, List<ScriptRewrite> rewrites)
    {
        var program = Parse(text)!;
        var used = ReferencedNames(program);
        var edits = new List<(int Start, int Length, string Text)>();
        foreach (var c in program.Items.OfType<ConstSyntax>().Where(c => !used.Contains(c.Name)))
        {
            var (start, length) = WholeLines(text, c.Span.Start, c.Span.Length);
            edits.Add((start, length, string.Empty));
            rewrites.Add(new ScriptRewrite(ScriptOptimizationRules.ConstUnused, LineOf(text, c.Span.Start), c.Name));
        }

        return Apply(text, edits);
    }

    private static string ConstInline(string text, List<ScriptRewrite> rewrites, bool mutation)
    {
        var program = Parse(text)!;

        // Ім'я, яке десь ще оголошено (var/output/параметр/функція), не підставляємо: посилання могло б означати не константу.
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in program.Items)
        {
            switch (item)
            {
                case StatementSyntax s:
                    declared.UnionWith(ScriptSyntax.Declared(s));
                    break;
                case FunctionSyntax f:
                    declared.Add(f.Name);
                    declared.UnionWith(f.Params.Select(p => p.Name));
                    break;
                default:
                    break;
            }
        }

        // Константа в умові `reject when` чи `registry as of` — її ім'я в тексті причини відхилення: не підставляємо.
        foreach (var item in program.Items)
        {
            IEnumerable<Expr> visibleText = item switch
            {
                RegistryAsOfSyntax r => [r.Date],
                StatementSyntax s => RejectConditions(s),
                _ => [],
            };
            declared.UnionWith(visibleText.SelectMany(ScriptSyntax.Names));
        }

        var targets = new Dictionary<string, (ConstSyntax Const, string Literal)>(StringComparer.Ordinal);
        var edits = new List<(int Start, int Length, string Text)>();
        foreach (var c in program.Items.OfType<ConstSyntax>())
        {
            // ⚠ Мутація (лише перевірка доказу): число згенерованої константи З одиницею змінюється на місці — так доказ
            // показує, що межові входи біля порогів (73.6 / 736 / 7360 …) ловлять зсув числа і там, де правило константу лишає.
            if (mutation && c.Unit is not null && GeneratedConstName().IsMatch(c.Name) && c.Value is ConstScalarSyntax { IsNumber: true } kept)
            {
                var number = text.Substring(kept.Span.Start, kept.Span.Length).Trim();
                edits.Add((kept.Span.Start, kept.Span.Length, number + (number.Contains('.', StringComparison.Ordinal) ? "1" : ".1")));
                rewrites.Add(new ScriptRewrite(ScriptOptimizationRules.ConstInline, LineOf(text, c.Span.Start), c.Name + " (mutation)"));
            }

            // Константа з одиницею (`: one`, `: t`…) лишається: одиниця бере участь у перевірці й перетворенні одиниць і в описі
            // кроку трейсу, а літерал її не має.
            if (!GeneratedConstName().IsMatch(c.Name) || declared.Contains(c.Name) || c.Unit is not null || c.Value is not ConstScalarSyntax scalar)
            {
                continue;
            }

            var source = text.Substring(scalar.Span.Start, scalar.Span.Length).Trim();
            string literal;
            if (scalar.IsNumber)
            {
                if (mutation)
                {
                    source += source.Contains('.', StringComparison.Ordinal) ? "1" : ".1";
                }

                // Від'ємне число — у дужках: `a - -1` чи `x ^ -0.5` інакше розібралися б інакше.
                literal = source.StartsWith('-') ? "(" + source + ")" : source;
            }
            else if (scalar.Value is string s)
            {
                literal = ScriptSyntax.StringLiteral(s);
            }
            else
            {
                continue;
            }

            targets[c.Name] = (c, literal);
        }

        if (targets.Count == 0 && edits.Count == 0)
        {
            return text;
        }

        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in program.Items)
        {
            IEnumerable<Expr> roots = item switch
            {
                FunctionSyntax f => [f.Body],
                RegistryAsOfSyntax r => [r.Date],
                StatementSyntax s => ScriptSyntax.SubtreeRoots(s),
                _ => [],
            };
            foreach (var node in roots.SelectMany(ScriptSyntax.AllNodes))
            {
                if (node is NameExpr n && targets.TryGetValue(n.Name, out var target))
                {
                    edits.Add((n.Span.Start, n.Span.Length, target.Literal));
                    uses[n.Name] = uses.GetValueOrDefault(n.Name) + 1;
                }
            }
        }

        foreach (var (name, (c, literal)) in targets)
        {
            var (start, length) = WholeLines(text, c.Span.Start, c.Span.Length);
            edits.Add((start, length, string.Empty));
            rewrites.Add(new ScriptRewrite(
                ScriptOptimizationRules.ConstInline, LineOf(text, c.Span.Start),
                string.Create(CultureInfo.InvariantCulture, $"{name} = {literal} ({uses.GetValueOrDefault(name)} use(s))")));
        }

        return Apply(text, edits);
    }

    private static IEnumerable<Expr> RejectConditions(StatementSyntax statement)
    {
        if (statement is RejectSyntax r)
        {
            yield return r.Cond;
        }

        foreach (var block in ScriptSyntax.Blocks(statement))
        {
            foreach (var s in block.Statements)
            {
                foreach (var e in RejectConditions(s))
                {
                    yield return e;
                }
            }
        }
    }

    // ───── повторні вирази ─────

    private sealed record Candidate(
        string Key, BlockContext Block, int StatementIndex, Expr First, List<Expr> Occurrences, string? ReuseName, int Score);

    private sealed record BlockContext(IReadOnlyList<StatementSyntax> Statements, HashSet<string> Outer);

    private static string? RepeatedExpression(string text, ScriptOptimizeOptions options, List<ScriptRewrite> rewrites)
    {
        var program = Parse(text);
        if (program is null)
        {
            return null;
        }

        var consts = program.Items.OfType<ConstSyntax>().Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var allDeclared = new HashSet<string>(consts, StringComparer.Ordinal);
        foreach (var item in program.Items)
        {
            switch (item)
            {
                case StatementSyntax s:
                    allDeclared.UnionWith(ScriptSyntax.Declared(s));
                    break;
                case FunctionSyntax f:
                    allDeclared.Add(f.Name);
                    allDeclared.UnionWith(f.Params.Select(p => p.Name));
                    break;
                case TableSyntax t:
                    allDeclared.Add(t.Alias);
                    break;
                default:
                    break;
            }
        }

        var top = program.Items.OfType<StatementSyntax>().ToList();
        Candidate? best = null;
        foreach (var candidate in Candidates(new BlockContext(top, []), consts, options))
        {
            if (best is null || candidate.Score > best.Score
                || (candidate.Score == best.Score && candidate.First.Span.Start < best.First.Span.Start))
            {
                best = candidate;
            }
        }

        if (best is null)
        {
            return null;
        }

        var edits = new List<(int Start, int Length, string Text)>();
        string name;
        if (best.ReuseName is { } reuse)
        {
            name = reuse;
        }
        else
        {
            var n = 1 + allDeclared.Select(d => SharedName().Match(d)).Where(m => m.Success)
                .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
            name = string.Create(CultureInfo.InvariantCulture, $"Shared{n}_");
            while (allDeclared.Contains(name))
            {
                n++;
                name = string.Create(CultureInfo.InvariantCulture, $"Shared{n}_");
            }

            var statement = best.Block.Statements[best.StatementIndex];
            var lineStart = text.LastIndexOf('\n', Math.Max(statement.Span.Start - 1, 0)) + 1;
            if (statement.Span.Start == 0)
            {
                lineStart = 0;
            }

            var indent = text[lineStart..statement.Span.Start];
            if (indent.Any(ch => ch is not (' ' or '\t')))
            {
                return null; // оператор не з початку рядка — вставляти var нікуди
            }

            var source = text.Substring(best.First.Span.Start, best.First.Span.Length);
            edits.Add((lineStart, 0, indent + "var " + name + " = " + source + ";\n"));
        }

        foreach (var occurrence in best.Occurrences)
        {
            edits.Add((occurrence.Span.Start, occurrence.Span.Length, name));
        }

        var line = LineOf(text, best.Block.Statements[best.StatementIndex].Span.Start);
        var result = Apply(text, edits);
        if (Parse(result) is null)
        {
            return null;
        }

        rewrites.Add(new ScriptRewrite(
            ScriptOptimizationRules.RepeatedExpression, line,
            string.Create(CultureInfo.InvariantCulture,
                $"{name} ← {Shorten(text.Substring(best.First.Span.Start, best.First.Span.Length))} ({best.Occurrences.Count} use(s){(best.ReuseName is null ? string.Empty : ", existing var")})")));
        return result;
    }

    private static string Shorten(string s)
    {
        s = Regex.Replace(s, @"\s+", " ");
        return s.Length <= 120 ? s : s[..117] + "...";
    }

    /// <summary>Кандидати в блоці (і рекурсивно у вкладених), з областю імен перед кожним оператором.</summary>
    private static IEnumerable<Candidate> Candidates(BlockContext block, HashSet<string> consts, ScriptOptimizeOptions options)
    {
        var statements = block.Statements;
        var inScope = new HashSet<string>(block.Outer, StringComparer.Ordinal);
        var ignoreBranches = options.Mutation == ScriptOptimizerMutation.RepeatedExpressionIgnoresBranches;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < statements.Count; i++)
        {
            var statement = statements[i];
            IEnumerable<ExprSite> rootsOfStatement = statement is RejectSyntax ? [] : ScriptSyntax.Roots(statement);

            // Імена, які піддерево від i-го оператора оголошує: вираз з таким іменем замінювати не можна (затінення/зміна).
            var redeclared = new HashSet<string>(StringComparer.Ordinal);
            for (var j = i; j < statements.Count; j++)
            {
                redeclared.UnionWith(ScriptSyntax.Declared(statements[j]));
            }

            foreach (var root in rootsOfStatement)
            {
                foreach (var site in ScriptSyntax.Descendants(root.Node, root.Unconditional))
                {
                    if (!(site.Unconditional || ignoreBranches) || !Worth(site.Node))
                    {
                        continue;
                    }

                    var key = ScriptSyntax.Key(site.Node);
                    if (!seen.Add(key))
                    {
                        continue; // перша безумовна поява вже розглянута раніше в блоці
                    }

                    if (!Invariant(site.Node, consts, inScope, redeclared)
                        || (options.NumericMode == NumericMode.Legacy && ScriptSyntax.MayBeNonFinite(site.Node)))
                    {
                        continue;
                    }

                    var occurrences = new List<Expr>();
                    for (var j = i; j < statements.Count; j++)
                    {
                        foreach (var r in ScriptSyntax.SubtreeRoots(statements[j], skipReject: true))
                        {
                            CollectOccurrences(r, key, occurrences);
                        }
                    }

                    // Наявний var з рівно цим виразом (без одиниці) — брати його, а не новий.
                    string? reuse = null;
                    if (statement is VarSyntax { Unit: null } v && ReferenceEquals(v.Init, root.Node) && ReferenceEquals(site.Node, root.Node)
                        && statements.Skip(i).SelectMany(ScriptSyntax.Declared).Count(d => d == v.Name) == 1)
                    {
                        reuse = v.Name;
                        occurrences.RemoveAll(o => ReferenceEquals(o, v.Init));
                    }

                    if (occurrences.Count < (reuse is null ? 2 : 1))
                    {
                        continue;
                    }

                    var size = ScriptSyntax.Size(site.Node);
                    var score = (occurrences.Count - (reuse is null ? 1 : 0)) * size;
                    yield return new Candidate(key, block, i, site.Node, occurrences, reuse, score);
                }
            }

            foreach (var nested in ScriptSyntax.Blocks(statement))
            {
                var outer = new HashSet<string>(inScope, StringComparer.Ordinal);
                if (statement is ForeachSubstanceSyntax f)
                {
                    outer.Add(f.VarName);
                }

                foreach (var c in Candidates(new BlockContext(nested.Statements, outer), consts, options))
                {
                    yield return c;
                }
            }

            // В області далі — лише власне ім'я оператора (var/output), не оголошення вкладених блоків.
            switch (statement)
            {
                case VarSyntax declaredVar:
                    inScope.Add(declaredVar.Name);
                    break;
                case OutputSyntax declaredOutput:
                    inScope.Add(declaredOutput.Code);
                    break;
                default:
                    break;
            }
        }
    }

    private static bool Worth(Expr e)
        => e is not (NameExpr or RowExpr or KeyExpr or EntryExpr or NumberExpr or StringExpr or BoolExpr or NullExpr or PeriodExpr or HeaderExpr)
           && (ScriptSyntax.Size(e) >= 7 || (ScriptSyntax.Size(e) >= 3 && ScriptSyntax.AllNodes(e).Any(n => n is CallExpr or LibCallExpr or AggregateExpr)));

    /// <summary>Вираз незмінний у межах рядка: лише рядок, ключі, довідники, період, константи й уже оголошені імена.</summary>
    private static bool Invariant(Expr e, HashSet<string> consts, HashSet<string> inScope, HashSet<string> redeclared)
    {
        foreach (var node in ScriptSyntax.AllNodes(e))
        {
            switch (node)
            {
                case NameExpr n:
                    if (redeclared.Contains(n.Name) || !(consts.Contains(n.Name) || inScope.Contains(n.Name)))
                    {
                        return false;
                    }

                    break;
                case MemberExpr { Target: NameExpr target } when inScope.Contains(target.Name):
                    break;
                default:
                    break;
            }
        }

        return true;
    }

    private static void CollectOccurrences(Expr root, string key, List<Expr> into)
    {
        // Вкладені входження того самого ключа неможливі (вираз не містить сам себе), тож після збігу вглиб не йдемо.
        var stack = new Stack<Expr>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (ScriptSyntax.Key(e) == key)
            {
                into.Add(e);
                continue;
            }

            foreach (var child in ScriptSyntax.Children(e).Reverse())
            {
                stack.Push(child.Node);
            }
        }
    }

    // ───── текст ─────

    /// <summary>Розширює діапазон до цілих рядків (разом із переводом рядка), якщо поза ним у рядку лише пробіли.</summary>
    private static (int Start, int Length) WholeLines(string text, int start, int length)
    {
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var end = start + length;
        var lineEnd = text.IndexOf('\n', end);
        lineEnd = lineEnd < 0 ? text.Length : lineEnd + 1;
        var before = text[lineStart..start];
        var after = text[end..lineEnd];
        return before.Trim().Length == 0 && after.Trim().Length == 0 ? (lineStart, lineEnd - lineStart) : (start, length);
    }

    private static string Apply(string text, List<(int Start, int Length, string Text)> edits)
    {
        if (edits.Count == 0)
        {
            return text;
        }

        var sb = new StringBuilder(text);
        foreach (var (start, length, replacement) in edits.OrderByDescending(e => e.Start).ThenByDescending(e => e.Length))
        {
            sb.Remove(start, length).Insert(start, replacement);
        }

        return sb.ToString();
    }
}
