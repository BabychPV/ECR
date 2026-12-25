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
/// <param name="ReasonKey">Explanation key when it is not; <c>null</c> when it is.</param>
/// <param name="Table">Table code — the <c>{table}</c> placeholder of the explanation.</param>
/// <param name="YearCells">The table is kept once a year: a cell without a month column can be bound too. Its number is that of the month of the row; a row without a month takes the newest month with data.</param>
public sealed record CellBindingSupportDto(bool Bindable, string? ReasonKey, string Table, bool YearCells);

/// <summary>
/// ✎ integ-pi-binding-next AC-1: asked before the user fills in the form. The cells of every table can be bound, those of a year
/// layout too: each keeps its number, its mark and its value of PI in the month that owns it (Q-17). Permission <c>Integration.View</c>
/// or <c>Integration.Manage</c>.
/// </summary>
/// <param name="store">Binding store (table).</param>
/// <param name="access">Access decisions.</param>
/// <param name="currentUser">Current user.</param>
/// <param name="monthRouter">Layouts of the tables.</param>
public sealed class CellBindingSupportHandler(
    ICellSourceBindingStore store, IAccessDecisionService access, ICurrentUser currentUser, IMonthColumnRouter? monthRouter = null)
{
    /// <summary>Binding support for a table; no table gives 404 <c>ECR-INT-0405</c>.</summary>
    /// <param name="tableDefId">Template table.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<CellBindingSupportDto> GetAsync(int tableDefId, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAnyAsync(access, currentUser, [ListDataSourcesHandler.Permission, SaveDataSourceHandler.Permission], ct)
            .ConfigureAwait(false);

        var table = await CellBindingSupport.RequireTableAsync(store, tableDefId, ct).ConfigureAwait(false);
        return new CellBindingSupportDto(Bindable: true, ReasonKey: null, table.Code, CellBindingSupport.IsYearTable(monthRouter, table));
    }
}
