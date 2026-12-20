// src/Ecr.Application/Ports/IConstantStore.cs

using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Ports;

/// <summary>
/// Reading methodology constants from the store.
/// </summary>
/// <remarks>
/// ⚠ <b>The port was introduced by decision Q-018 (option B).</b>
/// The port returns <b>candidates</b>, not a ready value: narrowing by category
/// and substance and choosing a temporal interval are domain
/// rules (FR-16.5), and they live in
/// <c>Ecr.Calculations.ConstantResolver</c>. In particular the rule "several candidates
/// for one date is a configuration error, not a reason to take the first" cannot be
/// verified if the store has already chosen one record.
/// </remarks>
public interface IConstantStore
{
    /// <summary>
    /// All constants of a version with this code — together with temporal variants
    /// and variants by category and substance.
    /// </summary>
    public Task<IReadOnlyList<MethodologyConstant>> GetCandidatesAsync(
        int methodologyVersionId, string code, CancellationToken ct);
}
