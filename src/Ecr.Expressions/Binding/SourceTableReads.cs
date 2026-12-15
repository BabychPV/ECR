using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;

namespace Ecr.Expressions.Binding;

/// <summary>
/// ✎ no-hardcode PR3 (людина 14.12: «надалі ми не маємо мати хардкоду»; DESIGN §3): які таблиці шаблону-джерела читає
/// <c>DOCVALUE(t, table, row)</c> — з AST, а не зі списку потоків у коді.
/// </summary>
/// <remarks>
/// <para>
/// Таблиця: літерал → <see cref="FormulaDependency.SourceTableLiteral"/>; <c>REGFIELD(REGFIND('R', …), 'F')</c> (чи
/// <c>REGONE</c>) з літералами R і F → <see cref="FormulaDependency.SourceTableRegistry"/>; умова <c>c ? a : b</c> — обидві
/// гілки; будь-що інше → <see cref="FormulaDependency.SourceTableAny"/> (усі таблиці шаблону — консервативно).
/// </para>
/// <para>
/// ⛔ Кількість ребер, які дає <see cref="DependencyExtractor"/>, не змінюється: ребро «документ шаблону» (одне на шаблон) отримує
/// перше читання, решта — НОВІ ребра в кінці (<see cref="Attach"/>). Позиції ребер діапазонів (<c>SortOrder</c>) читає
/// <c>PublishedRanges</c> повторним обходом видобувача — зсув зламав би опубліковані версії.
/// </para>
/// </remarks>
public static class SourceTableReads
{
    /// <summary>Читання <c>DOCVALUE</c> з літералом шаблону в деревах — без повторів (без регістру), упорядковано.</summary>
    /// <param name="roots">Корені виразів (формула, виклики скрипта).</param>
    public static IReadOnlyList<SourceTableRead> OfAll(IEnumerable<AstNode?> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var found = new List<SourceTableRead>();
        foreach (var root in roots.OfType<AstNode>())
        {
            foreach (var call in SourceDocumentForms.Calls(root))
            {
                if (call.Arguments.Count < 2
                    || call.Arguments[0] is not LiteralNode { Value: string template }
                    || string.IsNullOrWhiteSpace(template))
                {
                    continue;
                }

                found.AddRange(TableOf(call.Arguments[1]).Select(t => t with { TemplateCode = template }));
            }
        }

        return
        [
            .. found
                .DistinctBy(r => r.Key)
                .OrderBy(r => r.Key, StringComparer.Ordinal),
        ];
    }

    /// <summary>Читання одного дерева.</summary>
    /// <param name="root">Корінь виразу.</param>
    public static IReadOnlyList<SourceTableRead> Of(AstNode? root) => OfAll([root]);

    /// <summary>
    /// Описує ребра <c>DOCVALUE</c> одного джерела (формули чи версії методології): ребро шаблону без опису отримує перше
    /// читання свого шаблону, решта читань — нові ребра з <c>SortOrder</c> після найбільшого.
    /// </summary>
    /// <param name="edges">Ребра джерела (змінюється: описуються наявні, додаються нові).</param>
    /// <param name="reads">Читання з <see cref="OfAll"/>.</param>
    /// <param name="create">Нове ребро шаблону: код шаблону, <c>SortOrder</c>.</param>
    /// <returns>Додані ребра.</returns>
    public static IReadOnlyList<FormulaDependency> Attach(
        List<FormulaDependency> edges, IReadOnlyList<SourceTableRead> reads, Func<string, int, FormulaDependency> create)
    {
        ArgumentNullException.ThrowIfNull(edges);
        ArgumentNullException.ThrowIfNull(reads);
        ArgumentNullException.ThrowIfNull(create);

        var added = new List<FormulaDependency>();
        var next = edges.Count == 0 ? 0 : edges.Max(e => e.SortOrder) + 1;
        var templates = edges
            .Where(e => e.DependsOnKind == FormulaDependency.SourceDocumentKind && e.RowKey is not null)
            .Select(e => e.RowKey!)
            .Concat(edges.Count == 0 ? reads.Select(r => r.TemplateCode) : [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var template in templates)
        {
            var own = reads.Where(r => string.Equals(r.TemplateCode, template, StringComparison.OrdinalIgnoreCase)).ToList();
            var undescribed = edges
                .Where(e => e.DependsOnKind == FormulaDependency.SourceDocumentKind
                            && e.SourceTableKind is null
                            && string.Equals(e.RowKey, template, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Ребро без читання (розбір розійшовся з видобувачем) — усі таблиці: опис знято, дозапис не повторюється.
            foreach (var edge in undescribed.Skip(own.Count))
            {
                edge.DescribeSourceRead(FormulaDependency.SourceTableAny, null, null, null);
            }

            for (var i = 0; i < own.Count; i++)
            {
                var edge = i < undescribed.Count ? undescribed[i] : create(template, next++);
                edge.DescribeSourceRead(own[i].Kind, own[i].TableCode, own[i].RegistryCode, own[i].RegistryField);
                if (i >= undescribed.Count)
                {
                    edges.Add(edge);
                    added.Add(edge);
                }
            }
        }

        return added;
    }

    private static List<SourceTableRead> TableOf(AstNode table)
    {
        // ⛔ L7-01: ланцюг умов — рекурсія; глибше за стек — «усі таблиці» (консервативно), а не StackOverflowException.
        if (!TraversalStackGuard.TryEnter(table, null))
        {
            return [Any];
        }

        switch (table)
        {
            case LiteralNode { Value: string code } when !string.IsNullOrWhiteSpace(code):
                return [new SourceTableRead(string.Empty, FormulaDependency.SourceTableLiteral, code, null, null)];

            case FunctionNode when RegistryOf(table) is { } registry:
                return [new SourceTableRead(string.Empty, FormulaDependency.SourceTableRegistry, null, registry.Registry, registry.Field)];

            case ConditionalNode conditional:
                var branches = TableOf(conditional.WhenTrue).Concat(TableOf(conditional.WhenFalse)).ToList();
                return branches.Exists(b => b.Kind == FormulaDependency.SourceTableAny) ? [Any] : branches;

            default:
                return [Any];
        }
    }

    /// <summary><c>REGFIELD(REGFIND('R', …), 'F')</c> (чи <c>REGONE</c>) з літералами R і F — (R, F); інше — <c>null</c>.</summary>
    /// <param name="node">Вузол.</param>
    internal static (string Registry, string Field)? RegistryOf(AstNode node)
        => node is FunctionNode { Arguments.Count: 2 } field
           && string.Equals(field.Name, RegistryForms.Field, StringComparison.OrdinalIgnoreCase)
           && field.Arguments[1] is LiteralNode { Value: string fieldCode }
           && !string.IsNullOrWhiteSpace(fieldCode)
           && field.Arguments[0] is FunctionNode { Arguments.Count: > 0 } entry
           && (string.Equals(entry.Name, RegistryForms.Find, StringComparison.OrdinalIgnoreCase)
               || string.Equals(entry.Name, RegistryForms.One, StringComparison.OrdinalIgnoreCase))
           && ReferenceResolver.RegistryCodeLiteral(entry.Arguments[0]) is { } registry
           && !string.IsNullOrWhiteSpace(registry)
            ? (registry, fieldCode)
            : null;

    private static readonly SourceTableRead Any = new(string.Empty, FormulaDependency.SourceTableAny, null, null, null);
}

/// <summary>Одне читання <c>DOCVALUE</c>: шаблон-джерело і як названо таблицю.</summary>
/// <param name="TemplateCode">Код шаблону-джерела (літерал першого аргументу).</param>
/// <param name="Kind"><see cref="FormulaDependency.SourceTableAny"/>, <c>…Literal</c> чи <c>…Registry</c>.</param>
/// <param name="TableCode">Код таблиці (літерал).</param>
/// <param name="RegistryCode">Довідник R.</param>
/// <param name="RegistryField">Поле F довідника R.</param>
public sealed record SourceTableRead(string TemplateCode, byte Kind, string? TableCode, string? RegistryCode, string? RegistryField)
{
    /// <summary>Ключ без регістру для усунення повторів і порядку.</summary>
    public string Key => string.Join('\u001f', TemplateCode.ToUpperInvariant(), Kind,
        TableCode?.ToUpperInvariant(), RegistryCode?.ToUpperInvariant(), RegistryField?.ToUpperInvariant());
}
