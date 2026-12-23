// src/Ecr.Application/Calculations/MonthNumbersHistory.cs
using System.Text.Json;

namespace Ecr.Application.Calculations;

/// <summary>What one run of a month changed.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Columns">Columns with other numbers than in the previous run, ascending; <c>null</c> - unknown (any column).</param>
public sealed record MonthNumbersChange(long RunId, IReadOnlyList<int>? Columns);

/// <summary>
/// perf-chain-only-months-that-read-changes: which columns of a month got other numbers, run by run. Kept in the profile of the month's
/// current run (<c>calc.CalculationRun.ModulesProfileJson</c>, key <c>numbersChanged</c>) and carried from run to run, so that a later
/// month that reads this one can be asked at any time: did anything you read change after your own run?
/// </summary>
/// <remarks>
/// ⛔ A month too many is a cost, a month too few is a wrong number: everything not known for certain is "changed".
/// <para>
/// The later month is never touched. A change it does not read says nothing about it, so it is not behind for ever; a change it reads stays
/// in the list until its own run is newer, so two changes in a row are both seen, and a chain that ended half way loses nobody.
/// </para>
/// <para>
/// The list needs no other run: cleaning old runs cannot take an entry away. When it is full, the oldest entry goes and
/// <paramref name="CompleteFrom"/> moves up; a month whose run is older than that is told "unknown".
/// </para>
/// </remarks>
/// <param name="CompleteFrom">All changes after this run are in <paramref name="Changes"/>; for a reader with an older run - unknown.</param>
/// <param name="Changes">Changes, oldest first.</param>
/// <param name="Setup">What the run was calculated with: tables of the document, bindings, versions of the methodologies.</param>
/// <param name="Tables">Tables of the month itself, copies of sheets included.</param>
public sealed record MonthNumbersHistory(
    long CompleteFrom, IReadOnlyList<MonthNumbersChange> Changes, string? Setup = null, string? Tables = null)
{
    /// <summary>Entries carried forward: about as many recalculations of one month as a day of editing brings.</summary>
    public const int MaxChanges = 20;

    /// <summary>Columns named in one entry; more are "unknown" (a long list in every profile, and such a change is read somewhere anyway).</summary>
    public const int MaxColumns = 200;

    /// <summary>Key of the profile.</summary>
    public const string ProfileKey = "numbersChanged";

    /// <summary>The history after one more run of the month.</summary>
    /// <param name="previous">
    /// History of the run that was current; <c>null</c> - it has none (a run before the update, a run of the whole project, no run).
    /// </param>
    /// <param name="runId">The new run.</param>
    /// <param name="columns">What it changed; empty - nothing, <c>null</c> - unknown.</param>
    /// <param name="setup">See <see cref="Setup"/>; another one than before - what changed is unknown.</param>
    /// <param name="tables">See <see cref="Tables"/>; the same.</param>
    public static MonthNumbersHistory After(
        MonthNumbersHistory? previous, long runId, IReadOnlyCollection<int>? columns, string? setup, string? tables)
    {
        if (previous is null)
        {
            // Nothing to compare with: whoever read this month earlier must be calculated.
            return new MonthNumbersHistory(runId, [], setup, tables);
        }

        // Columns of another version, a binding moved to another column: the numbers may be the same and still be read by somebody else.
        var known = columns is { Count: <= MaxColumns } && setup is not null && tables is not null && previous.Setup == setup && previous.Tables == tables
            ? columns.Distinct().Order().ToList()
            : null;
        var from = previous.CompleteFrom;
        List<MonthNumbersChange> changes = [.. previous.Changes];
        if (known is not { Count: 0 })
        {
            changes.Add(new MonthNumbersChange(runId, known));
        }

        while (changes.Count > MaxChanges)
        {
            from = Math.Max(from, changes[0].RunId);
            changes.RemoveAt(0);
        }

        return new MonthNumbersHistory(from, changes, setup, tables);
    }

    /// <summary>What changed in this month after the run <paramref name="readerRunId"/> of a month that reads it.</summary>
    /// <returns>The columns; empty - nothing; <c>null</c> - unknown, so the reader must be calculated.</returns>
    public IReadOnlySet<int>? ChangedAfter(long readerRunId)
    {
        if (readerRunId < CompleteFrom)
        {
            return null;
        }

        var columns = new HashSet<int>();
        foreach (var change in Changes.Where(c => c.RunId > readerRunId))
        {
            if (change.Columns is null)
            {
                return null;
            }

            columns.UnionWith(change.Columns);
        }

        return columns;
    }

    /// <summary>The value of <see cref="ProfileKey"/>.</summary>
    public object ToProfile()
        => new { from = CompleteFrom, setup = Setup, tables = Tables, changes = Changes.Select(c => new { run = c.RunId, columns = c.Columns }).ToList() };

    /// <summary>Reads the history from a stored profile.</summary>
    /// <param name="profileJson">Stored profile.</param>
    /// <returns><c>null</c> - no history: a run before the update, an old or damaged profile.</returns>
    public static MonthNumbersHistory? Read(string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(ProfileKey, out var stored))
            {
                return null;
            }

            var changes = new List<MonthNumbersChange>();
            foreach (var item in stored.GetProperty("changes").EnumerateArray())
            {
                var columns = item.GetProperty("columns");
                changes.Add(new MonthNumbersChange(
                    item.GetProperty("run").GetInt64(),
                    columns.ValueKind == JsonValueKind.Null ? null : [.. columns.EnumerateArray().Select(c => c.GetInt32())]));
            }

            return new MonthNumbersHistory(
                stored.GetProperty("from").GetInt64(), changes, Text(stored, "setup"), Text(stored, "tables"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // A damaged record must not read as "nothing changed".
            return null;
        }
    }

    private static string? Text(JsonElement stored, string name)
        => stored.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
