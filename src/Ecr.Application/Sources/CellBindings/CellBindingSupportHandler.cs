// src/Ecr.Application/Sources/CellBindings/CellBindingSupportHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Sources.CellBindings;

/// <summary>
/// ✎ integ-pi-binding-next AC-1: whether the table's cells can be bound to PI, and if not, why (a catalog key).
/// </summary>
/// <param name="Bindable">Binding is possible: the "PI" tab and the dialog offer the action.</param>
/// <param name="ReasonKey">Explanation key when it is not (<c>piBinding.routedTable</c>); <c>null</c> when it is.</param>
/// <param name="Table">Table code — the <c>{table}</c> placeholder of the explanation.</param>
public sealed record CellBindingSupportDto(bool Bindable, string? ReasonKey, string Table);

/// <summary>
/// ✎ integ-pi-binding-next AC-1: the same check that refuses the write (<c>CreateCellBindingsHandler.RefuseRoutedTable</c>,
/// Q-17), before the user fills in the form. A table with month routing (year layout: <c>MonthsInColumns</c> or
/// <c>PerPeriodInstance</c> of a <c>YearWithMonthColumns</c> version) gives <c>Bindable = false</c>. The router decides by the
/// version layout, not the template code: the client guesses nothing. Permission <c>Integration.View</c> or <c>Integration.Manage</c>.
/// </summary>
/// <param name="store">Binding store (table).</param>
/// <param name="monthRouter">Q-17 month routing.</param>
/// <param name="access">Access decisions.</param>
/// <param name="currentUser">Current user.</param>
public sealed class CellBindingSupportHandler(
    ICellSourceBindingStore store, IMonthColumnRouter monthRouter, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Explanation key: the table routes months (Q-17), binding is not supported yet.</summary>
    public const string RoutedTableReasonKey = "piBinding.routedTable";

    /// <summary>Binding support for a table; no table gives 404 <c>ECR-INT-0405</c>.</summary>
    /// <param name="tableDefId">Template table.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<CellBindingSupportDto> GetAsync(int tableDefId, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAnyAsync(access, currentUser, [ListDataSourcesHandler.Permission, SaveDataSourceHandler.Permission], ct)
            .ConfigureAwait(false);

        var table = await CellBindingSupport.RequireTableAsync(store, tableDefId, ct).ConfigureAwait(false);
        var routed = IsRouted(monthRouter, table);

        return new CellBindingSupportDto(!routed, routed ? RoutedTableReasonKey : null, table.Code);
    }

    /// <summary>The rule shared with the write refusal: the router is on and the table is routed.</summary>
    /// <param name="monthRouter">Router.</param>
    /// <param name="table">Table.</param>
    internal static bool IsRouted(IMonthColumnRouter monthRouter, Domain.Entities.Configuration.TableDef table)
        => monthRouter is { Enabled: true } && monthRouter.AppliesToTable(table);
}
