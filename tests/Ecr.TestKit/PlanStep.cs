using System.Data.Common;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.TestKit;

/// <summary>A seek or scan of an actual plan: what it read, by which index, and which columns it was sought by.</summary>
/// <remarks>Rows, not pages, tell whether foreign rows are read: an index that gets one more level costs more pages for the same rows.</remarks>
/// <param name="Statement">Start of the statement.</param>
/// <param name="Kind">Index Seek, Clustered Index Scan and so on.</param>
/// <param name="Table">Table without its schema.</param>
/// <param name="Index">Index.</param>
/// <param name="SoughtBy">Columns compared for equality by the seek, in alphabetical order.</param>
/// <param name="Rows">Rows read, also those a condition then dropped.</param>
/// <param name="Lookups">How often it ran.</param>
/// <param name="Pages">Logical reads.</param>
public sealed record PlanStep(string Statement, string Kind, string Table, string Index, string SoughtBy, long Rows, long Lookups, long Pages)
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    /// <summary>Runs the recorded commands once more, each with its actual plan. What they write is the caller's to roll back.</summary>
    public static async Task<List<PlanStep>> ReplayAsync(SqlConnection connection, SqlTransaction? transaction, PlanRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(recorder);
        var steps = new List<PlanStep>();
        foreach (var (text, parameters) in recorder.Commands)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = 300;
            command.Parameters.AddRange([.. parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
            command.CommandText = "SET STATISTICS XML ON;\n" + text + "\nSET STATISTICS XML OFF;";
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            do
            {
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string xml && xml.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        steps.AddRange(XDocument.Parse(xml).Descendants(Ns + "RelOp").SelectMany(Of));
                    }
                }
            }
            while (await reader.NextResultAsync().ConfigureAwait(false));
        }

        return steps;
    }

    /// <inheritdoc />
    public override string ToString() => $"  {Table}.{Index} {Kind} by ({SoughtBy}): {Rows} rows, {Lookups} lookups, {Pages} pages: {Statement}";

    private static IEnumerable<PlanStep> Of(XElement step)
    {
        if (step.Element(Ns + "IndexScan") is not { } access || access.Element(Ns + "Object") is not { } place)
        {
            yield break;
        }

        var threads = step.Elements(Ns + "RunTimeInformation").Elements(Ns + "RunTimeCountersPerThread").ToList();
        var soughtBy = access.Descendants(Ns + "SeekKeys").Elements(Ns + "Prefix").Elements(Ns + "RangeColumns").Elements(Ns + "ColumnReference")
            .Select(c => (string?)c.Attribute("Column") ?? string.Empty)
            .Where(c => !c.StartsWith("PtnId", StringComparison.Ordinal))
            .Distinct().Order(StringComparer.Ordinal);
        var statement = ((string?)step.Ancestors(Ns + "StmtSimple").FirstOrDefault()?.Attribute("StatementText") ?? string.Empty)
            .Replace('\r', ' ').Replace('\n', ' ').Trim();
        yield return new PlanStep(
            statement[..Math.Min(statement.Length, 110)],
            (string?)step.Attribute("PhysicalOp") ?? string.Empty,
            NameOf(place, "Table"),
            NameOf(place, "Index"),
            string.Join(", ", soughtBy),
            threads.Sum(t => Math.Max(Count(t, "ActualRowsRead"), Count(t, "ActualRows"))),
            threads.Sum(t => Count(t, "ActualExecutions")),
            threads.Sum(t => Count(t, "ActualLogicalReads")));
    }

    private static string NameOf(XElement place, string attribute) => ((string?)place.Attribute(attribute) ?? string.Empty).Trim('[', ']');

    private static long Count(XElement thread, string attribute) => (long?)thread.Attribute(attribute) ?? 0;
}

/// <summary>Keeps the commands of a context that read, with their parameters, while it is on.</summary>
public sealed class PlanRecorder : DbCommandInterceptor
{
    public bool IsOn { get; set; }

    public List<(string Text, SqlParameter[] Parameters)> Commands { get; } = [];

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (IsOn)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.OfType<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
        }

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}
