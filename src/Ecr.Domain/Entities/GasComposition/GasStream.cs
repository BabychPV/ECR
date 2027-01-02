// src/Ecr.Domain/Entities/GasComposition/GasStream.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.GasComposition;

/// <summary>A gas stream of the «Gas composition» screen (<c>gas.Stream</c>): its own record, not an entry of a registry.</summary>
/// <remarks>
/// A stream that was moved keeps the id of its registry entry; a new one gets an id above <see cref="FirstOwnId"/>, out of the range of registry
/// entries, so what was stored about a composition still points at it.
/// </remarks>
public sealed class GasStream : Entity<long>
{
    /// <summary>First id of a stream and of a version created here; an id of a registry entry is an <c>int</c>.</summary>
    public const long FirstOwnId = 10_000_000_000;

    private GasStream() { }

    /// <summary>Creates a stream.</summary>
    /// <param name="streamId">Number of the stream, from <c>gas.StreamIdSeq</c>.</param>
    /// <param name="code">Code by which a calculation script names the stream.</param>
    /// <param name="name">Name.</param>
    /// <param name="isOnshore">Onshore or offshore.</param>
    public GasStream(int streamId, string code, string name, bool isOnshore)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(streamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        StreamId = streamId;
        Code = code;
        Name = name;
        IsOnshore = isOnshore;
    }

    /// <summary>Number of the stream in the source system, also for the streams created here; unique.</summary>
    public int StreamId { get; private set; }

    /// <summary>Code by which a calculation script names the stream; never changes.</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Number as people write it; not unique.</summary>
    public string? Number { get; set; }

    /// <summary>Name; unique together with <see cref="IsOnshore"/> among the streams that aren't deleted.</summary>
    public string Name { get; set; } = null!;

    /// <summary>Onshore (<c>true</c>) or offshore.</summary>
    public bool IsOnshore { get; set; }

    /// <summary>Sour stream.</summary>
    public bool IsSour { get; set; }

    /// <summary>Stream of a heat and material balance.</summary>
    public bool IsHmb { get; set; }

    /// <summary>Document of the heat and material balance.</summary>
    public string? HmbDoc { get; set; }

    /// <summary>Group of the stream.</summary>
    public int? StreamGroup { get; set; }

    /// <summary>Not offered in lists.</summary>
    public bool IsHidden { get; set; }

    /// <summary>Deleted; the record stays for its history.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>Who changed the record last; <c>null</c> - a move of data.</summary>
    public int? ChangedByUserId { get; set; }
}
