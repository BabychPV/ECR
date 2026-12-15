using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;

namespace Ecr.Expressions.Binding;

/// <summary>
/// ✎ no-hardcode PR5 (координатор 15.12, варіант b — без міграції; картка AC-1 «зв'язки будуються автоматично з методологій
/// (AST, як B176)»): як текст рядка (паливо, потік) веде до таблиці шаблону-джерела в аргументі таблиці <c>DOCVALUE</c> — з AST,
/// а не зі словника й пар у коді.
/// </summary>
/// <remarks>
/// <para>
/// <c>REGFIELD(REGFIND('R', …), 'F')</c> — довідник R: текст = ключ запису, таблиця = поле F (записи читає викликач).
/// Умова <c>if(x = 'текст', 'таблиця', …)</c> (чи <c>c ? a : b</c>, літерал з будь-якого боку <c>=</c>) — пара
/// «текст → таблиця»; гілки обходяться далі. Літерал на місці таблиці без такої умови — однозначний сам (таблиця = текст
/// читає викликач із таблиць джерела).
/// </para>
/// <para>
/// ⛔ Неоднозначно (<see cref="SourceTableMapping.Ambiguous"/>) — і викликач називає це проблемою, а не вгадує: літерал таблиці
/// в гілці умови іншої форми (<c>&lt;&gt;</c>, <c>OR</c>, функція) чи в гілці «інакше» (таблиця для всіх інших текстів), або
/// ланцюг глибший за стек.
/// </para>
/// </remarks>
public static class SourceTableMappings
{
    /// <summary>Відображення «текст → таблиця» всіх викликів <c>DOCVALUE</c> у деревах.</summary>
    /// <param name="roots">Корені виразів (формула, виклики скрипта).</param>
    public static SourceTableMapping Of(IEnumerable<AstNode?> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var walk = new Walk();
        foreach (var root in roots.OfType<AstNode>())
        {
            foreach (var call in SourceDocumentForms.Calls(root).Where(c => c.Arguments.Count >= 2))
            {
                walk.Table(call.Arguments[1]);
            }
        }

        return new SourceTableMapping(
            [.. walk.Pairs.DistinctBy(p => (p.Key.ToUpperInvariant(), p.Value.ToUpperInvariant()))],
            [.. walk.Registries.DistinctBy(r => (r.Registry.ToUpperInvariant(), r.Field.ToUpperInvariant()))],
            walk.Ambiguous);
    }

    private sealed class Walk
    {
        private readonly List<Parsing.ExpressionDiagnostic> _diagnostics = [];

        public List<KeyValuePair<string, string>> Pairs { get; } = [];

        public List<SourceRegistryField> Registries { get; } = [];

        public bool Ambiguous { get; private set; }

        public void Table(AstNode node)
        {
            if (!TraversalStackGuard.TryEnter(node, _diagnostics))
            {
                Ambiguous = true;
                return;
            }

            if (SourceTableReads.RegistryOf(node) is { } registry)
            {
                Registries.Add(new SourceRegistryField(registry.Registry, registry.Field));
                return;
            }

            if (Branches(node) is not { } branches)
            {
                return;
            }

            var (condition, whenTrue, whenFalse) = branches;

            if (TextOf(whenTrue) is { } table)
            {
                if (EqualityText(condition) is { } text)
                {
                    Pairs.Add(KeyValuePair.Create(text, table));
                }
                else
                {
                    Ambiguous = true;
                }
            }

            if (TextOf(whenFalse) is not null)
            {
                Ambiguous = true;
            }

            Table(whenTrue);
            Table(whenFalse);
        }

        private static (AstNode Condition, AstNode WhenTrue, AstNode WhenFalse)? Branches(AstNode node) => node switch
        {
            ConditionalNode c => (c.Condition, c.WhenTrue, c.WhenFalse),
            FunctionNode { Arguments.Count: 3 } f when string.Equals(f.Name, "if", StringComparison.OrdinalIgnoreCase)
                => (f.Arguments[0], f.Arguments[1], f.Arguments[2]),
            _ => null,
        };

        /// <summary><c>x = 'текст'</c> чи <c>'текст' = x</c>, де x — не літерал.</summary>
        private static string? EqualityText(AstNode condition)
            => condition is BinaryNode { Operator: BinaryOperator.Equal } equal
                ? (TextOf(equal.Left), TextOf(equal.Right)) switch
                {
                    ({ } text, null) => text,
                    (null, { } text) => text,
                    _ => null,
                }
                : null;

        private static string? TextOf(AstNode node)
            => node is LiteralNode { Value: string text } && !string.IsNullOrWhiteSpace(text) ? text : null;
    }
}

/// <summary>Довідник R і поле F з <c>REGFIELD(REGFIND('R', …), 'F')</c>: текст = ключ запису R, таблиця = поле F.</summary>
/// <param name="Registry">Код довідника R.</param>
/// <param name="Field">Код поля F.</param>
public sealed record SourceRegistryField(string Registry, string Field);

/// <summary>Відображення «текст → таблиця джерела» з виразів.</summary>
/// <param name="Pairs">Пари з умов у порядку обходу.</param>
/// <param name="Registries">Довідники R / поля F у порядку обходу.</param>
/// <param name="Ambiguous">Є літерал таблиці, якого текст однозначно не дає.</param>
public sealed record SourceTableMapping(
    IReadOnlyList<KeyValuePair<string, string>> Pairs, IReadOnlyList<SourceRegistryField> Registries, bool Ambiguous);
