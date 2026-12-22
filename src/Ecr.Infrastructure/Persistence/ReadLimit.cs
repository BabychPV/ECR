namespace Ecr.Infrastructure.Persistence;

/// <summary>A read that gives everything or refuses; never a part without a word.</summary>
internal static class ReadLimit
{
    /// <summary>The rows, if they are all there: read <c>limit + 1</c> of them first.</summary>
    /// <param name="rows">Rows read with <c>Take(limit + 1)</c>.</param>
    /// <param name="limit">The most rows the caller can work with.</param>
    /// <param name="what">What the rows are, for the message.</param>
    /// <exception cref="InvalidOperationException">There are more rows than the limit.</exception>
    public static List<T> Whole<T>(List<T> rows, int limit, string what)
        => rows.Count <= limit
            ? rows
            : throw new InvalidOperationException($"More than {limit} {what}: the list cannot be read whole.");
}
