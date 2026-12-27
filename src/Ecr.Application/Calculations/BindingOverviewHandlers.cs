// src/Ecr.Application/Calculations/BindingOverviewHandlers.cs
using System.Globalization;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;

namespace Ecr.Application.Calculations;

/// <summary>ms-bindings-summary: what the program connected by itself in numbers, exceptions and problems as short lines.</summary>
public sealed class GetBindingSummaryHandler(
    ICalculationBindingStore bindings,
    IMethodologyDraftStore drafts,
    IMethodologyStore methodologies,
    MonthColumnCodes monthCodes,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IUnitCatalog? units = null)
{
    /// <summary>Permission.</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Reads the summary.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="NotFoundException">There is no such methodology.</exception>
    public async Task<BindingSummaryDto> HandleAsync(int methodologyId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var overview = await BindingOverview
            .LoadAsync(
                methodologyId, withLiveTables: true, bindings, drafts, methodologies, monthCodes, DateOnly.FromDateTime(clock.UtcNow), ct, units)
            .ConfigureAwait(false);
        return overview.Summarize();
    }
}

/// <summary>What the full list of bindings is narrowed to.</summary>
/// <param name="Search">Part of a table, column, output or condition.</param>
/// <param name="State">Kind (<see cref="BindingState"/>).</param>
/// <param name="TemplateVersionId">Template version.</param>
public sealed record BindingListFilter(string? Search = null, string? State = null, int? TemplateVersionId = null);

/// <summary>Bindings of a methodology to document columns (<c>D-69</c>), in pages for the screen.</summary>
/// <remarks>The whole list for scripts stays in <see cref="ListCalculationBindingsHandler"/>: they would take a page for all of it.</remarks>
public sealed class GetBindingPageHandler(
    ICalculationBindingStore bindings,
    IMethodologyDraftStore drafts,
    IMethodologyStore methodologies,
    MonthColumnCodes monthCodes,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IUnitCatalog? units = null)
{
    /// <summary>Permission.</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Reads a page: current template versions first, then the newest; inside a version by table, column and output.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="filter">Search, kind and template version.</param>
    /// <param name="page">Page size and the cursor of the previous page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Bindings, switched-off ones included; the total is of all that match.</returns>
    /// <exception cref="NotFoundException">There is no such methodology.</exception>
    /// <exception cref="BusinessRuleException">Page size, cursor or kind is not valid.</exception>
    public async Task<PagedResult<BindingRowDto>> HandleAsync(
        int methodologyId, BindingListFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        if (!page.IsValid)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Page size is outside 1..{CursorRequest.MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                    ["max"] = CursorRequest.MaxLimit.ToString(CultureInfo.InvariantCulture),
                });
        }

        var skip = 0;
        if (page.Cursor is not null && !int.TryParse(page.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out skip))
        {
            throw Invalid("cursor");
        }

        BindingState? state = null;
        if (!string.IsNullOrWhiteSpace(filter.State))
        {
            state = Enum.GetValues<BindingState>()
                .Where(s => string.Equals(s.ToString(), filter.State, StringComparison.OrdinalIgnoreCase))
                .Select(s => (BindingState?)s)
                .FirstOrDefault() ?? throw Invalid("state");
        }

        var overview = await BindingOverview
            .LoadAsync(
                methodologyId, withLiveTables: false, bindings, drafts, methodologies, monthCodes, DateOnly.FromDateTime(clock.UtcNow), ct, units)
            .ConfigureAwait(false);

        var search = filter.Search?.Trim();
        var found = overview.Bindings
            .Where(b => state is null || b.State == state)
            .Where(b => filter.TemplateVersionId is null || b.Table.Version.Id == filter.TemplateVersionId)
            .Where(b => string.IsNullOrEmpty(search)
                        || b.Table.Code.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || b.Fact.ColumnCode.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || b.Fact.OutputCode.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || b.Fact.MatchJson.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var next = (long)skip + page.Limit;

        return new PagedResult<BindingRowDto>(
            [
                .. found.Skip(skip).Take(page.Limit).Select(b => new BindingRowDto(
                    new CalculationBindingDto(
                        b.Fact.Id, b.Fact.TableDefId, b.Fact.ColumnDefId, methodologyId, b.Fact.OutputCode, b.Fact.MatchJson,
                        b.Fact.IsActive, b.Table.Code, b.Table.NameL10n, b.Fact.ColumnCode),
                    b.State,
                    b.Table.Version.TemplateCode,
                    b.Table.Version.Version,
                    overview.IsCurrent(b.Table.Version))),
            ],
            next < found.Count ? next.ToString(CultureInfo.InvariantCulture) : null,
            found.Count);
    }

    private static BusinessRuleException Invalid(string parameter)
        => new(
            ErrorCodes.RequestInvalid,
            $"Parameter '{parameter}' of the bindings list is not valid.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REQ-0422.bindingListInvalid",
                ["parameter"] = parameter,
            });
}
