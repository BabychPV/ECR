using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Infrastructure.Persistence;

/// <summary>A read that gives everything or refuses; never a part without a word.</summary>
internal static class ReadLimit
{
    /// <summary>The rows, if they are all there: read <c>limit + 1</c> of them first.</summary>
    /// <param name="rows">Rows read with <c>Take(limit + 1)</c>.</param>
    /// <param name="limit">The most rows the caller can work with.</param>
    /// <param name="what">What the rows are, for the log.</param>
    /// <param name="messageKey">Text for the person: which list and, as <c>{limit}</c>, which number.</param>
    /// <exception cref="BusinessRuleException">There are more rows than the limit.</exception>
    public static List<T> Whole<T>(List<T> rows, int limit, string what, string messageKey)
        => rows.Count <= limit
            ? rows
            : throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                string.Create(CultureInfo.InvariantCulture, $"More than {limit} {what}: the list cannot be read whole."),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = messageKey,
                    ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
                });
}
