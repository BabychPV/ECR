// src/Ecr.Domain/Entities/GasComposition/GasCase.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.GasComposition;

/// <summary>A case of a gas stream (<c>gas.Case</c>): the name under which versions of a composition follow each other.</summary>
public sealed class GasCase : Entity<int>
{
    private GasCase() { }

    /// <summary>Creates a case.</summary>
    /// <param name="streamId">Stream.</param>
    /// <param name="name">Name, unique within the stream.</param>
    public GasCase(long streamId, string name)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(streamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        StreamId = streamId;
        Name = name;
    }

    /// <summary>Stream.</summary>
    public long StreamId { get; private set; }

    /// <summary>Name, unique within the stream.</summary>
    public string Name { get; set; } = null!;

    /// <summary>Deleted; the record stays for its history.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>Who changed the record last; <c>null</c> - a move of data.</summary>
    public int? ChangedByUserId { get; set; }
}
