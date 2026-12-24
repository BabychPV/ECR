// src/Ecr.Domain/Entities/Configuration/ApprovedBindingSet.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// The result bindings a sheet was approved with (R4). A set is stored once per distinct content and never changes, so
/// any number of approvals share it.
/// </summary>
/// <remarks>
/// A sheet approved without bindings has an empty set. <c>wf.ApprovalState.ApprovedBindingSetId</c> = <c>NULL</c> is a
/// different thing: nothing is frozen, and the live bindings apply.
/// Sets are written by one SQL statement only (<c>ApprovedBindingSetSql</c>), therefore there is no public constructor.
/// </remarks>
public sealed class ApprovedBindingSet : Entity<int>
{
    private ApprovedBindingSet() { }

    /// <summary>The sheet the set belongs to.</summary>
    public int SheetDefId { get; private set; }

    /// <summary>SHA-256 of the content (every item, in the order of the binding id).</summary>
    public byte[] ContentHash { get; private set; } = [];
}

/// <summary>One binding of an approved set: the values of <see cref="CalculationBinding"/> at the approval.</summary>
/// <remarks>
/// Values, not a reference: the live binding may be changed, switched off or gone. The id stays because the binding with
/// the largest id wins when two of them match one cell.
/// </remarks>
public sealed class ApprovedBindingSetItem
{
    private ApprovedBindingSetItem() { }

    public int SetId { get; private set; }

    /// <summary>Id of the binding at the approval; no foreign key.</summary>
    public int BindingId { get; private set; }

    public int TableDefId { get; private set; }
    public int ColumnDefId { get; private set; }
    public int MethodologyId { get; private set; }
    public string OutputCode { get; private set; } = null!;
    public string MatchJson { get; private set; } = null!;
}
