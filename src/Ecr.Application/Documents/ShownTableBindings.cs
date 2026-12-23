// src/Ecr.Application/Documents/ShownTableBindings.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// R4: the bindings whose methodologies the header of a table names ("Calculated by", the star of a required input). Each column
/// goes by the month that owns it: approved - the bindings of the approval, otherwise the present ones, so the header names the
/// methodology whose number the column shows.
/// </summary>
internal sealed class ShownTableBindings
{
    private readonly IReadOnlyList<ColumnResultBinding>? _bindings;

    private ShownTableBindings(IReadOnlyList<Group> groups, IReadOnlyList<ColumnResultBinding>? bindings)
    {
        Groups = groups;
        _bindings = bindings;
        Key = bindings is null
            ? string.Empty
            : string.Join(';', bindings
                .OrderBy(b => b.ColumnDefId).ThenBy(b => b.MethodologyId).ThenBy(b => b.OutputCode, StringComparer.Ordinal)
                .Select(b => string.Create(CultureInfo.InvariantCulture, $"{b.ColumnDefId}={b.MethodologyId}.{b.OutputCode}")));
    }

    /// <summary>Methodologies of the table for some of its columns.</summary>
    /// <param name="MethodologyIds">Ids in ascending order, never empty.</param>
    /// <param name="Columns">The columns they apply to; <c>null</c> - all.</param>
    internal sealed record Group(IReadOnlyList<int> MethodologyIds, IReadOnlySet<int>? Columns);

    /// <summary>No binding.</summary>
    public static ShownTableBindings None { get; } = new([], null);

    /// <summary>
    /// The columns by the methodologies of their month: one group, unless the approvals of a year table differ from each other or
    /// from the present bindings.
    /// </summary>
    public IReadOnlyList<Group> Groups { get; }

    /// <summary>The same text for the same bindings (part of a cache key); empty when the store knows no approvals.</summary>
    public string Key { get; }

    /// <summary>Reads the bindings; one command once the approved sets are in memory, as many as before.</summary>
    /// <param name="methodologies">Store of the methodologies; a test double without approvals gives the present ones.</param>
    /// <param name="router">Owner months of the columns of a year table.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="instance">The opened table.</param>
    /// <param name="table">Its definition.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<ShownTableBindings> ReadAsync(
        IMethodologyStore methodologies, IMonthColumnRouter? router, long documentId, TableInstanceRef instance, TableDef table,
        CancellationToken ct)
    {
        if (methodologies is not IApprovedResultBindings store)
        {
            var ids = await methodologies.GetMethodologyIdsBoundToTableAsync(table.Id, ct).ConfigureAwait(false);
            return ids.Count == 0 ? None : new ShownTableBindings([new Group(ids, null)], null);
        }

        var owners = await OwnersAsync(router, documentId, instance, table, ct).ConfigureAwait(false);
        var read = await store
            .GetResultBindingsWithoutVersionsAsync(
                documentId, [instance.PeriodKey, .. owners.Values.Distinct().Where(p => p != instance.PeriodKey)], [table.Id], ct)
            .ConfigureAwait(false);

        var shown = new List<ColumnResultBinding>();
        var groups = new Dictionary<string, (List<int> Ids, HashSet<int> Columns)>(StringComparer.Ordinal);
        foreach (var month in table.Columns
                     .Where(c => !c.IsDeleted)
                     .Select(c => c.Id)
                     .GroupBy(c => owners.GetValueOrDefault(c, instance.PeriodKey)))
        {
            var columns = month.ToHashSet();
            var bindings = read.Of(month.Key, instance.SheetCopyId, table.Id);
            shown.AddRange(bindings.Where(b => columns.Contains(b.ColumnDefId)));

            List<int> ids = [.. bindings.Select(b => b.MethodologyId).Distinct().Order()];
            var key = string.Join('.', ids);
            if (groups.TryGetValue(key, out var known))
            {
                known.Columns.UnionWith(columns);
            }
            else
            {
                groups[key] = (ids, columns);
            }
        }

        // A month without a binding counts when the groups are told apart: its columns take no star from the others.
        var single = groups.Count == 1;
        return new ShownTableBindings(
            [.. groups.Values.Where(g => g.Ids.Count > 0).Select(g => new Group(g.Ids, single ? null : g.Columns))], shown);
    }

    /// <summary>Code and name of the methodologies of the shown bindings.</summary>
    /// <param name="methodologies">Store of the methodologies.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ColumnBindingInfo>> DescribeAsync(IMethodologyStore methodologies, int tableDefId, CancellationToken ct)
        => _bindings is not null && methodologies is IApprovedResultBindings store
            ? store.DescribeBindingsAsync(_bindings, ct)
            : methodologies.GetColumnBindingsOfTableAsync(tableDefId, ct);

    /// <remarks>The document of the router is kept for the request, and the slice has already asked for it: no command here.</remarks>
    private static async Task<Dictionary<int, int>> OwnersAsync(
        IMonthColumnRouter? router, long documentId, TableInstanceRef instance, TableDef table, CancellationToken ct)
    {
        if (router is not { Enabled: true } || instance.SheetCopyId is not null || !router.AppliesToTable(table))
        {
            return [];
        }

        var view = new PeriodKey(instance.PeriodKey);
        var routing = await router.GetDocumentAsync(documentId, view, ct).ConfigureAwait(false);
        return routing is null
            ? []
            : (await router.ForeignColumnsAsync(routing, table, view, ct).ConfigureAwait(false))
                .ToDictionary(f => f.Column.Id, f => f.OwnerPeriod.Value);
    }
}
