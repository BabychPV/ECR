// src/Ecr.Infrastructure/Persistence/PeriodSheetRule.cs
using System.Linq.Expressions;
using System.Reflection;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ B2 L1 (знахідка 14): запис правила <see cref="PeriodSheetScope"/> усередині ДОВІЛЬНИХ запитів EF — як виклик
/// <see cref="StateOf"/> у лямбдах з <c>Any</c>/<c>Count</c>/<c>Where</c>, де рядок складу й період відомі лише в середині
/// предиката (смуга року, фільтр стану, лічильники). Перед виконанням запит проходить <see cref="Expand{T}"/>, що
/// підставляє на місце виклику вираз <see cref="PeriodSheetScope.StateSheetDefIdExpression"/> (той самий LINQ-вигляд правила,
/// а не друга копія).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="StateOf"/> — лише позначка для дерева виразів: поза <see cref="Expand{T}"/> вона кидає виняток (EF не вміє її
/// перекласти, тож забутий <c>Expand</c> видно відразу, а не мовчки хибним станом).
/// </para>
/// <para>
/// ⚠ Запит, що ПОСИЛАЄТЬСЯ на інший <see cref="IQueryable{T}"/> із <see cref="StateOf"/> (захоплений змінною), цей
/// інший запит мусить пройти <see cref="Expand{T}"/> раніше: захоплений запит усередині виразу не видно.
/// </para>
/// <para>
/// Результат <see cref="StateOf"/> — <c>int?</c>: <c>null</c> — аркуша у версії періоду немає (рядок у періоді не
/// рахується). Порівняння <c>a.SheetDefId == StateOf(s, p)</c> із <c>null</c> хибне, тож «немає аркуша» стану не дає; щоб рядок
/// ще й випав зі складу періоду (а не став чернеткою), додають <c>StateOf(s, p) != null</c>.
/// </para>
/// </remarks>
internal static class PeriodSheetRule
{
    private static readonly MethodInfo StateOfMethod =
        typeof(PeriodSheetRule).GetMethod(nameof(StateOf), BindingFlags.Public | BindingFlags.Static)!;

    /// <summary>
    /// <c>SheetDefId</c>, під яким живе стан рядка складу <paramref name="sheet"/> у періоді <paramref name="periodKey"/>;
    /// <c>null</c> — аркуша в періоді немає. Лише для виразів, що проходять <see cref="Expand{T}"/>.
    /// </summary>
    /// <param name="sheet">Рядок складу документа.</param>
    /// <param name="periodKey">Період (<c>Рік*100+№</c>).</param>
    /// <exception cref="InvalidOperationException">Виклик поза запитом EF, що пройшов <see cref="Expand{T}"/>.</exception>
    public static int? StateOf(DocumentSheet sheet, int periodKey)
        => throw new InvalidOperationException(
            "PeriodSheetRule.StateOf is a marker for EF queries: the query must go through PeriodSheetRule.Expand(db).");

    /// <summary>Підставляє правило <see cref="PeriodSheetScope"/> на місця викликів <see cref="StateOf"/>.</summary>
    /// <typeparam name="T">Елемент запиту.</typeparam>
    /// <param name="query">Запит із викликами <see cref="StateOf"/>.</param>
    /// <param name="db">Контекст (правило читає <c>cfg.SheetDef</c> і <c>doc.Document</c>).</param>
    /// <returns>Той самий запит без позначок.</returns>
    public static IQueryable<T> Expand<T>(this IQueryable<T> query, EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(db);
        var rewritten = new Expander(db).Visit(query.Expression);
        return ReferenceEquals(rewritten, query.Expression) ? query : query.Provider.CreateQuery<T>(rewritten);
    }

    /// <summary>Замінює виклики <see cref="StateOf"/> тілом правила (СВІЖЕ дерево на кожне місце — окремі параметри лямбд).</summary>
    private sealed class Expander(EcrDbContext db) : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method != StateOfMethod)
            {
                return base.VisitMethodCall(node);
            }

            var rule = PeriodSheetScope.StateSheetDefIdExpression(db);
            var map = new Dictionary<ParameterExpression, Expression>
            {
                [rule.Parameters[0]] = Visit(node.Arguments[0]),
                [rule.Parameters[1]] = Visit(node.Arguments[1]),
            };
            return new ParameterReplacer(map).Visit(rule.Body);
        }
    }

    /// <summary>Підставляє вирази-аргументи на місце параметрів правила.</summary>
    private sealed class ParameterReplacer(IReadOnlyDictionary<ParameterExpression, Expression> map) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => map.TryGetValue(node, out var replacement) ? replacement : base.VisitParameter(node);
    }
}
