using Ecr.Domain.Enums;

namespace Ecr.Domain.Services;

/// <summary>
/// F250: whether the periods of a project have a place for columns of single months. A month has, and so has a year: it is the period of all twelve.
/// A quarter, or a period the project cuts for itself, is several months, and nobody can say which of them a month column of its document takes.
/// </summary>
/// <remarks>
/// Asked whenever a project and a version of a template are put together for the first time. The pairs that exist stay as they are: nothing asks this
/// about a project that is opened, filled or calculated.
/// </remarks>
public static class MonthColumnFit
{
    /// <summary>Whether a project with such periods can be made with a template that has month columns.</summary>
    /// <param name="kind">The periods of the project.</param>
    public static bool Holds(PeriodKind kind) => kind is PeriodKind.Monthly or PeriodKind.Yearly;
}
