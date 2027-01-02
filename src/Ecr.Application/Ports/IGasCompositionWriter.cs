// src/Ecr.Application/Ports/IGasCompositionWriter.cs
using Ecr.Application.GasComposition;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>Attributes of a stream that a person changes.</summary>
/// <param name="Name">Name.</param>
/// <param name="Number">Number.</param>
/// <param name="IsOnshore">Onshore.</param>
/// <param name="IsSour">Sour.</param>
/// <param name="IsHmb">A stream of the heat and mass balance.</param>
/// <param name="HmbDoc">Its document.</param>
/// <param name="Group">Group.</param>
/// <param name="Hidden">Hidden in lists.</param>
public sealed record GasStreamFields(
    string Name, string? Number, bool IsOnshore, bool IsSour, bool IsHmb, string? HmbDoc, int? Group, bool Hidden);

/// <summary>A version as it is to be stored.</summary>
/// <param name="Window">Days it is valid.</param>
/// <param name="Values">Properties; the shares are in <paramref name="Shares"/>.</param>
/// <param name="NoComposition">The version has no shares on purpose.</param>
/// <param name="Shares">Mol % by the entry of the component.</param>
public sealed record GasVersionContent(
    ValidityWindow Window, GasVersionValues Values, bool NoComposition, IReadOnlyDictionary<long, decimal> Shares);

/// <summary>
/// Writes the gas composition (E05). Every call is stored at once, in the transaction of the caller, so that the order of the calls is the order in which
/// the days of neighbouring versions change.
/// </summary>
public interface IGasCompositionWriter
{
    /// <summary>A new stream; its number in the source isn't given twice.</summary>
    /// <param name="fields">Attributes.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Id and number of the stream.</returns>
    public Task<(long Id, int StreamId)> AddStreamAsync(GasStreamFields fields, int userId, CancellationToken ct);

    /// <summary>Attributes of a stream.</summary>
    /// <param name="id">Stream.</param>
    /// <param name="fields">Attributes.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task UpdateStreamAsync(long id, GasStreamFields fields, int userId, CancellationToken ct);

    /// <summary>A stream with its cases and versions; what they were stays readable for the approved months.</summary>
    /// <param name="id">Stream.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task DeleteStreamAsync(long id, int userId, CancellationToken ct);

    /// <summary>A new version; its case is added when the stream has none with this name.</summary>
    /// <param name="streamId">Stream.</param>
    /// <param name="caseName">Case.</param>
    /// <param name="code">Code.</param>
    /// <param name="ruleParse">Rule of the source, taken over from the version before.</param>
    /// <param name="content">What it holds.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Id of the version.</returns>
    public Task<long> AddVersionAsync(
        long streamId, string caseName, string code, string? ruleParse, GasVersionContent content, int userId, CancellationToken ct);

    /// <summary>What a version holds.</summary>
    /// <param name="id">Version.</param>
    /// <param name="content">What it is to hold: a share that isn't in it goes.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task UpdateVersionAsync(long id, GasVersionContent content, int userId, CancellationToken ct);

    /// <summary>Days of the neighbours.</summary>
    /// <param name="adjustments">Versions and their days.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task SetWindowsAsync(IReadOnlyList<GasVersionAdjustment> adjustments, int userId, CancellationToken ct);

    /// <summary>A version; the last one takes its case along.</summary>
    /// <param name="id">Version.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task DeleteVersionAsync(long id, int userId, CancellationToken ct);

    /// <summary>A case of a stream gets another name.</summary>
    /// <param name="versionId">A version of the case.</param>
    /// <param name="name">Name.</param>
    /// <param name="userId">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task RenameCaseAsync(long versionId, string name, int userId, CancellationToken ct);
}
