// src/Ecr.Application/Templates/ColumnResultHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates;

/// <summary>
/// fx-column-shows-result: the results a month column can show and the ones the columns of the table show now. Permission of editing: the
/// form of a column asks.
/// </summary>
public sealed class GetTableResultsHandler(
    ITemplateVersionStore store,
    ITemplateConnectionStore connections,
    IMethodologyStore methodologies,
    MonthColumnCodes monthCodes,
    IClock clock,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Permission.</summary>
    public const string Permission = "Template.Edit";

    /// <summary>Reads the results.</summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="NotFoundException">There is no such version or table.</exception>
    public async Task<TableResultsDto> HandleAsync(int templateVersionId, int tableDefId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);
        var table = SaveColumnDefHandler.FindTable(version, tableDefId);
        if (!SetColumnResultHandler.HasMonthsInColumns(version, table))
        {
            return new TableResultsDto(false, [], []);
        }

        var live = table.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Id);
        var links = (await store.ListMonthInputAliasesAsync(templateVersionId, ct).ConfigureAwait(false))
            .Where(a => a.TableDefId == tableDefId && live.ContainsKey(a.ColumnDefId))
            .Select(a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId));
        var names = new MonthColumnNames(links, monthCodes);

        var templateCode = await connections.FindTemplateCodeAsync(templateVersionId, ct).ConfigureAwait(false);
        var scripts = await PublishedScripts
            .ReadAsync(
                await connections.ListMethodologyVersionsAsync(ct).ConfigureAwait(false), [table.Code], methodologies, clock, ct)
            .ConfigureAwait(false);

        return new TableResultsDto(
            true,
            [
                .. scripts
                    .Where(s => ScriptOutputColumns.NamesTable(ScriptOutputColumns.RowTables(s.Script), templateCode, table.Code))
                    .SelectMany(s => s.Script.Outputs.Select(o => (s.Version, Output: o)))
                    .DistinctBy(x => (x.Version.MethodologyId, x.Output.Code.ToUpperInvariant()))
                    .OrderBy(x => x.Output.Code, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Version.MethodologyId)
                    .Select(x => new AvailableResultDto(x.Output.Code, x.Output.UnitCode, x.Version.NameL10n)),
            ],
            [
                .. live.Values
                    .Where(SetColumnResultHandler.TakesResult)
                    .OrderBy(c => c.Ordinal).ThenBy(c => c.Id)
                    .Select(c => new ColumnShownResultDto(
                        c.Code, c.HeaderL10n, c.MonthNumber!.Value, c.HeaderGroupId,
                        table.HeaderGroups.FirstOrDefault(g => g.Id == c.HeaderGroupId)?.HeaderL10n,
                        names.NamesOf(c) is [var held, ..] ? held : null, names.IsLinked(c.Id))),
            ]);
    }
}

/// <summary>
/// fx-column-shows-result: the author says which result a month column shows, instead of a guess by its code. Writes the links of the
/// template (<c>cfg.MonthInputAlias</c>) of the asked columns only; the calculation, the publication and the methodology page read them.
/// </summary>
/// <remarks>
/// A name no methodology has yet is accepted: the column stays empty until a methodology with such a result is published. No name - the
/// column is without a link again, and its code decides as before.
///
/// ⛔ A name with a link is held only by its linked columns (<see cref="MonthColumnNames"/>). The first choice of a name would therefore
/// take it from the columns that show it by their codes: they get a link of their own in the same save and show what they showed.
///
/// ⛔ A copy of a version takes the bindings along, and the publication connects only columns nothing fills. So a binding of the whole
/// table to another result goes with the choice; the publication connects the column anew. A binding with a row condition or a switched
/// off one is the work of a person: the choice is refused.
/// </remarks>
public sealed class SetColumnResultHandler(
    ITemplateVersionStore store,
    ITemplateConnectionStore connections,
    IBindingMonthStore bindingMonths,
    MonthColumnCodes monthCodes,
    IMetadataCache metadataCache,
    IAuditWriter audit,
    IUnitOfWork uow,
    IClock clock,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Saves the choice.</summary>
    /// <param name="templateVersionId">Draft.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="columnCode">Month column.</param>
    /// <param name="result">Name of the result; empty - none is chosen.</param>
    /// <param name="wholeGroup">Also for the other month columns of its header group, each in its own month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="BusinessRuleException">
    /// The column cannot show a result, another column shows it in the same month, a person has bound the column, or an approval from before
    /// R4 would show another number.
    /// </exception>
    public async Task HandleAsync(
        int templateVersionId, int tableDefId, string columnCode, string? result, bool wholeGroup, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, GetTableResultsHandler.Permission, ct).ConfigureAwait(false);
        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                ErrorCodes.Unauthorized,
                "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var version = await store.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);
        version.EnsureStructurallyMutable();
        var table = SaveColumnDefHandler.FindTable(version, tableDefId);
        var column = GetColumnDefHandler.FindLive(table, columnCode);
        var name = string.IsNullOrWhiteSpace(result) ? null : EcrCode.Create(result.Trim()).Value;
        // Without a name there is nothing to check: a column that is no month column any more gives its link back too.
        var columns = name is null && !wholeGroup ? [column] : Targets(version, table, column, wholeGroup);
        RequireFreeCode(table, name);

        version.TouchDraft(userId, clock.UtcNow);
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                await DraftVersionLock.EnsureDraftUnderLockAsync(store, version, token).ConfigureAwait(false);

                // Read under the lock: another author may have given the result to another column a moment ago.
                var ids = columns.Select(c => c.Id).ToHashSet();
                var links = (await store.ListMonthInputAliasesAsync(templateVersionId, token).ConfigureAwait(false))
                    .Where(a => a.TableDefId == tableDefId).ToList();
                var byCode = name is null ? [] : ShownByCode(table, links, ids, name);
                RequireFreeMonths(table, columns, links.Where(a => !ids.Contains(a.ColumnDefId)), byCode, name);

                // The form shows the first name of a column, so the choice is about that one; another name was set by an import.
                var own = links.Where(a => ids.Contains(a.ColumnDefId)).ToLookup(a => a.ColumnDefId);
                List<MonthInputAlias> chosen = name is null
                    ? []
                    : [.. columns.Concat(byCode).Select(c => new MonthInputAlias(tableDefId, name, c.MonthNumber!.Value, c.Id))];
                List<MonthInputAlias> kept =
                [
                    .. own.SelectMany(g => g.Skip(1))
                        .Where(a => !string.Equals(a.Alias, name, StringComparison.OrdinalIgnoreCase))
                        .Select(a => new MonthInputAlias(tableDefId, a.Alias, a.MonthNumber, a.ColumnDefId)),
                ];
                await connections.ReplaceColumnLinksAsync(ids, chosen, kept, token).ConfigureAwait(false);

                // Without a name and without a link before nothing has changed.
                var removed = await ReleaseBindingsAsync(
                    version, table, [.. columns.Where(c => name is not null || own.Contains(c.Id))],
                    [.. links.Where(a => !ids.Contains(a.ColumnDefId)), .. chosen, .. kept], name, token).ConfigureAwait(false);
                await audit.WriteStructureChangeAsync(
                    new StructureChangeRecord(
                        clock.UtcNow, templateVersionId, nameof(MonthInputAlias), column.Id, ChangeClass.Safe, "Update",
                        JsonSerializer.Serialize(new
                        {
                            links = links.Where(a => ids.Contains(a.ColumnDefId))
                                .Select(a => new { columnDefId = a.ColumnDefId, result = a.Alias, month = a.MonthNumber }),
                            removedBindings = removed
                                .Select(b => new { columnDefId = b.ColumnDefId, methodologyId = b.MethodologyId, result = b.OutputCode }),
                        }),
                        JsonSerializer.Serialize(columns.Concat(byCode).Select(c => new { columnDefId = c.Id, result = name, month = c.MonthNumber })),
                        ChangeReason: null, ChangedByUserId: userId, CorrelationId: currentUser.CorrelationId),
                    token).ConfigureAwait(false);
                await uow.SaveChangesAsync(token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // The snapshot of the version carries the links.
        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);
    }

    /// <summary>Months stand in columns: only there the template can link a column to a result (<see cref="PublishChecks.CheckMonthInputAliases"/>).</summary>
    /// <param name="version">Template version.</param>
    /// <param name="table">Table.</param>
    internal static bool HasMonthsInColumns(TemplateVersion version, TableDef table)
        => version.Layout == TemplateLayout.YearWithMonthColumns && table.LayoutKind == TableLayoutKind.MonthsInColumns;

    /// <summary>A calculated column of a month.</summary>
    /// <param name="column">Column.</param>
    internal static bool TakesResult(ColumnDef column)
        => column is { IsDeleted: false, DataType: CellDataType.Calculated, IsMonthColumn: true, MonthNumber: not null };

    private static List<ColumnDef> Targets(TemplateVersion version, TableDef table, ColumnDef column, bool wholeGroup)
    {
        if (!HasMonthsInColumns(version, table) || !TakesResult(column))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Column {column.Code} cannot show a result: only a calculated month column of a table with months in columns can.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.resultNeedsMonthColumn",
                    ["columnCode"] = column.Code,
                    ["columnName"] = column.HeaderL10n,
                });
        }

        if (!wholeGroup || column.HeaderGroupId is not { } groupId)
        {
            return [column];
        }

        var group = table.Columns.Where(c => TakesResult(c) && c.HeaderGroupId == groupId).ToList();
        return group.DistinctBy(c => c.MonthNumber).Count() == group.Count
            ? group
            : throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"The header group of column {column.Code} has several columns of one month: they cannot all show one result.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.resultGroupRepeatsMonth",
                    ["columnCode"] = column.Code,
                    ["columnName"] = column.HeaderL10n,
                });
    }

    /// <summary>A name that is also the code of a column would mean two columns at once.</summary>
    private static void RequireFreeCode(TableDef table, string? name)
    {
        if (name is not null && table.Columns.Any(c => !c.IsDeleted && string.Equals(c.Code, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Table {table.Code} has a column with the code {name}: that column shows the result already.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.resultIsColumnCode",
                    ["result"] = name,
                });
        }
    }

    /// <summary>Removes the automatic bindings of the columns to results they do not show any more.</summary>
    /// <param name="version">Draft.</param>
    /// <param name="table">Table.</param>
    /// <param name="columns">Columns whose choice has changed.</param>
    /// <param name="links">All links of the table after the choice.</param>
    /// <param name="name">Name of the result; <c>null</c> - none is chosen.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<List<CalculationBinding>> ReleaseBindingsAsync(
        TemplateVersion version, TableDef table, List<ColumnDef> columns, List<MonthInputAlias> links, string? name, CancellationToken ct)
    {
        var live = table.Columns.Where(c => !c.IsDeleted).Select(c => c.Id).ToHashSet();
        var names = new MonthColumnNames(
            links.Where(a => live.Contains(a.ColumnDefId)).Select(a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId)), monthCodes);
        var bound = (await connections.ListColumnBindingsAsync([.. columns.Select(c => c.Id)], ct).ConfigureAwait(false))
            .ToLookup(b => b.Binding.ColumnDefId);

        var removed = new List<CalculationBinding>();
        foreach (var column in columns)
        {
            var asRead = new LiveColumn(column.Id, column.Code, column.DataType, column.IsMonthColumn, column.MonthNumber, column.UnitId);
            var others = bound[column.Id]
                .Where(b => !b.Binding.IsActive || !ScriptOutputColumns.IsColumnOf(b.Binding.OutputCode, asRead, names)).ToList();
            var isFilled = bound[column.Id].Count() > others.Count;

            // A switched off binding stops the publication from connecting the column; it matters only while a result is wanted.
            var byPerson = others.FirstOrDefault(b => b.Binding.IsActive
                ? !BindingPredicate.AreEquivalent(b.Binding.MatchJson, ScriptOutputColumns.WholeTable)
                : name is not null && !isFilled);
            if (byPerson is not null)
            {
                throw new BusinessRuleException(
                    ErrorCodes.TemplateInvalid,
                    $"Column {column.Code} of table {table.Code} has a binding a person has set: {byPerson.Binding.OutputCode}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.resultBoundByPerson",
                        ["columnCode"] = column.Code,
                        ["columnName"] = column.HeaderL10n,
                        ["result"] = byPerson.Binding.OutputCode,
                        ["methodology"] = byPerson.MethodologyNameL10n,
                    });
            }

            removed.AddRange(others.Where(b => b.Binding.IsActive).Select(b => b.Binding));
        }

        if (removed.Count == 0)
        {
            return removed;
        }

        connections.RemoveBindings(removed);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        // Asked after all are gone: two of them would otherwise vouch for each other. The columns of one result have one answer.
        foreach (var same in removed.GroupBy(b => (b.MethodologyId, b.OutputCode)))
        {
            var first = same.First();
            var approved = await bindingMonths.ListApprovedWithNumbersAsync(
                new BindingNumbersQuestion(table.Id, first.ColumnDefId, first.MethodologyId, first.OutputCode, SwitchesOn: false), ct)
                .ConfigureAwait(false);
            if (approved.Count > 0)
            {
                var column = columns.Single(c => c.Id == first.ColumnDefId);
                var sheet = version.Sheets.FirstOrDefault(s => s.Id == approved[0].SheetDefId);
                throw ApprovedBindingNumbers.Refusal(
                    approved, first.OutputCode, new BoundColumnRef(table.Id, column.Code, column.DataType, column.HeaderL10n),
                    sheet?.NameL10n.Get(currentUser.Language) ?? string.Empty);
            }
        }

        return removed;
    }

    /// <summary>The other columns that show the result by their codes, as long as no column is linked to it.</summary>
    private List<ColumnDef> ShownByCode(TableDef table, List<MonthInputAlias> links, HashSet<int> chosen, string name)
    {
        var live = table.Columns.Where(c => !c.IsDeleted).Select(c => c.Id).ToHashSet();
        var names = new MonthColumnNames(
            links.Where(a => live.Contains(a.ColumnDefId)).Select(a => new MonthLink(a.Alias, a.MonthNumber, a.ColumnDefId)), monthCodes);
        return
        [
            .. table.Columns.Where(c => TakesResult(c) && !chosen.Contains(c.Id) && !names.IsLinked(c.Id)
                                        && names.NamesOf(c).Contains(name, StringComparer.OrdinalIgnoreCase)),
        ];
    }

    private static void RequireFreeMonths(
        TableDef table, List<ColumnDef> columns, IEnumerable<MonthInputAlias> others, List<ColumnDef> byCode, string? name)
    {
        var months = columns.Select(c => c.MonthNumber!.Value).ToHashSet();
        var linked = others
            .Where(a => string.Equals(a.Alias, name, StringComparison.OrdinalIgnoreCase))
            .Select(a => (Month: a.MonthNumber, Column: table.Columns.FirstOrDefault(c => c.Id == a.ColumnDefId)));
        var taken = linked
            .Concat(byCode.Select(c => (Month: c.MonthNumber!.Value, Column: (ColumnDef?)c)))
            .Where(x => months.Contains(x.Month))
            .ToList();
        if (name is null || taken.Count == 0)
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Result {name} of month {taken[0].Month} is already shown by column {taken[0].Column?.Code} of table {table.Code}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.resultMonthTaken",
                ["result"] = name,
                ["month"] = taken[0].Month.ToString(CultureInfo.InvariantCulture),
                ["columnCode"] = taken[0].Column?.Code ?? string.Empty,
                ["columnName"] = taken[0].Column?.HeaderL10n,
            });
    }
}
