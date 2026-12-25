// src/Ecr.Application/Ports/IMethodologyRuleTexts.cs
namespace Ecr.Application.Ports;

/// <summary>
/// The expressions from which a reader finds what the category rule or the formulas of a methodology version ask for: of many versions
/// and dates together.
/// </summary>
/// <remarks>
/// Implemented by the store behind <see cref="IMethodologyStore"/>; a store without it (a test double) is asked version by version
/// (<see cref="IMethodologyStore.GetCategoryRuleAsync"/>, <see cref="IMethodologyStore.GetFormulasAsync"/>,
/// <see cref="IMethodologyStore.GetLibraryContentsAsync"/>).
/// </remarks>
public interface IMethodologyRuleTexts
{
    /// <summary>Texts of the named versions; the number of commands does not depend on how many versions and dates there are.</summary>
    /// <param name="wanted">Version and the date its libraries are taken for (a library has versions of its own).</param>
    /// <param name="categoryRules">
    /// <c>true</c> - the category rule and the formulas, no formulas for a version without a rule; <c>false</c> - the formulas alone.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Every wanted pair; dates with the same library versions share one instance.</returns>
    public Task<IReadOnlyDictionary<(int VersionId, DateOnly OnDate), MethodologyRuleTexts>> GetRuleTextsAsync(
        IReadOnlyCollection<(int VersionId, DateOnly OnDate)> wanted, bool categoryRules, CancellationToken ct);
}

/// <summary>A formula as text.</summary>
/// <param name="Code">Code.</param>
/// <param name="Expression">Expression.</param>
public sealed record MethodologyFormulaText(string Code, string Expression);

/// <summary>Expressions of a methodology version and of the libraries it takes on a date.</summary>
/// <param name="CategoryRule">Category rule; <c>null</c> - the version has none or it was not asked for.</param>
/// <param name="Own">Formulas of the version in the order of evaluation.</param>
/// <param name="Libraries">Formulas of its libraries: by the code of the library, then in the order of evaluation.</param>
public sealed record MethodologyRuleTexts(
    string? CategoryRule, IReadOnlyList<MethodologyFormulaText> Own, IReadOnlyList<MethodologyFormulaText> Libraries);
