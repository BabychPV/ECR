// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncQueryBounds.Probe.cs
namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture: джерело проби змін власного запиту потоку — одна таблиця (вʼюха) гілки з колонками, з яких
/// гілка бере ID події і час зміни.
/// </summary>
/// <param name="From">Текст таблиці гілки як у запиті (ланцюжок імен, напр. <c>[Master].[Category].[View_V]</c>).</param>
/// <param name="IdColumn">Колонка джерела, що дає ID події потоку.</param>
/// <param name="ModifiedColumn">Колонка джерела, що дає час зміни потоку.</param>
public sealed record ProbeSource(string From, string IdColumn, string ModifiedColumn);

/// <content>Розбір джерел проби змін (<see cref="ChangeProbeSources"/>).</content>
public static partial class SyncQueryBounds
{
    /// <summary>
    /// ✎ integ-pi-read-architecture: різні таблиці гілок ділимого власного запиту, з яких можна дешево прочитати «ID + час зміни»
    /// подій місяця (пробу змін) — кожна гілка читає ОДНУ таблицю без зʼєднань, а ID і час зміни потоку в її результаті — прості
    /// колонки цієї таблиці (з псевдонімом чи без).
    /// </summary>
    /// <returns>Джерела (без повторів); <c>null</c> — проба для запиту неможлива (не ділимий, зʼєднання, вираз замість колонки,
    /// у потоку немає колонки зміни): синк читає місяці як раніше.</returns>
    /// <param name="query">Власний запит потоку.</param>
    /// <param name="rangeColumn">Колонка діапазону.</param>
    /// <param name="idColumn">Колонка ID події потоку (в результаті запиту).</param>
    /// <param name="modifiedColumn">Колонка часу зміни потоку (в результаті запиту).</param>
    public static IReadOnlyList<ProbeSource>? ChangeProbeSources(string? query, string? rangeColumn, string idColumn, string? modifiedColumn)
    {
        ArgumentNullException.ThrowIfNull(idColumn);
        if (string.IsNullOrWhiteSpace(modifiedColumn) || !IsMonthSplittable(query, rangeColumn))
        {
            return null;
        }

        var tokens = Tokenize(query!);
        if (tokens.Count > 0 && tokens[^1].Is(";"))
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        var sources = new List<ProbeSource>();
        foreach (var block in Blocks(tokens))
        {
            int from = -1, where = -1, depth = 0;
            for (var i = 0; i < block.Count; i++)
            {
                depth += block[i].Is("(") ? 1 : block[i].Is(")") ? -1 : 0;
                if (depth != 0)
                {
                    continue;
                }

                if (from < 0 && block[i].IsWord("FROM"))
                {
                    from = i;
                }
                else if (from >= 0 && block[i].IsWord("WHERE"))
                {
                    where = i;
                    break;
                }
            }

            if (from < 0 || where <= from + 1)
            {
                return null;
            }

            var table = block[(from + 1)..where];
            var items = SelectItems(block);
            if (!IsNameChain(table) || SourceColumn(items, idColumn) is not { } id || SourceColumn(items, modifiedColumn) is not { } modified)
            {
                return null;
            }

            var source = new ProbeSource(query![table[0].Start..table[^1].End], id, modified);
            if (!sources.Contains(source))
            {
                sources.Add(source);
            }
        }

        return sources;
    }

    /// <summary>Ланцюжок імен через крапку (<c>[a].[b].[c]</c>, <c>View</c>) — без псевдоніма, зʼєднань і підзапитів.</summary>
    private static bool IsNameChain(List<Token> chain)
    {
        if (chain.Count % 2 == 0)
        {
            return false;
        }

        for (var i = 0; i < chain.Count; i++)
        {
            if (i % 2 == 0 ? !chain[i].IsName || chain[i].IsWord("AS") : !chain[i].Is("."))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Колонка джерела, яку гілка віддає під іменем <paramref name="column"/>; вираз чи немає — <c>null</c>.</summary>
    private static string? SourceColumn(List<List<Token>> items, string column)
    {
        var item = items.FirstOrDefault(i => i.Count > 0 && Named(i, column));
        if (item is null)
        {
            return null;
        }

        var expression = Expression(item);
        return expression.Count == 1 && expression[0].IsName ? expression[0].Text : null;
    }
}
