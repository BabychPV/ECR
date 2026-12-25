// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.LateColumn.cs
using System.Globalization;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// area-f-late-column: a column was added to the template after a month was approved. The page of that month leaves it empty
/// (<c>LateColumnRule</c>), so a report of approved numbers must not show a number nobody approved.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    [Theory]
    [Trait("Requirement", "area-f-late-column")]
    [InlineData(DocumentStatus.Approved, WorkflowMode.SubmitApprove, "209901 ; 209902 100")]
    [InlineData(DocumentStatus.Submitted, WorkflowMode.SubmitApprove, "209901 100; 209902 100")] // no approval in force: the mark hides nothing
    [InlineData(DocumentStatus.Approved, WorkflowMode.None, "209901 100; 209902 100")]           // a version without approvals
    public async Task An_approved_month_has_no_number_of_a_column_added_later(DocumentStatus january, WorkflowMode workflow, string expected)
    {
        try
        {
            var (templateId, tpl) = await NewTemplateAsync();
            var older = await AddMixedVersionAsync(templateId);
            await SetLayoutAsync(older.VersionId, 0);
            var v = await AddMixedVersionAsync(templateId, computed: true, number: "2");   // has N_M01, the older one has not
            await SetLayoutAsync(v.VersionId, 0);
            await ExecuteAsync($"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)workflow} WHERE Id IN ({older.VersionId}, {v.VersionId})");
            var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
            foreach (var period in new[] { 209901, 209902 })
            {
                await InstanceAsync(doc, period, v.TableId);
                await AddCellAsync(doc, v.TableId, period, v.Cols["N_M01"], 100, calculated: false);
            }

            await StatesAsync(doc, v.TableId, (209901, (int)january), (209902, (int)DocumentStatus.Draft));
            await ExecuteAsync($"""
                INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                SELECT Id, {v.Cols["N_M01"]} FROM wf.ApprovalState WHERE DocumentId = {doc} AND PeriodKey = 209901;
                IF @@ROWCOUNT <> 1 THROW 50000, N'the mark is not there', 1;
                """);
            await GenerateAsync(older.VersionId, routing: false);
            await GenerateAsync(v.VersionId, routing: false);
            var dataset = await PublishDatasetAsync(tpl, ReportDatasetSourceShape.Wide, "N_M01");

            var stable = Sanitize($"v_{tpl}_S_T");
            var wrong = new List<string>();
            foreach (var (name, query) in new[]
                     {
                         ("view of the version", $"SELECT _PeriodKey, [N_M01] FROM rpt.[{stable}_v2] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"),
                         ("stable view", $"SELECT _PeriodKey, [N_M01] FROM rpt.[{stable}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"),
                         ("data set", $"SELECT _PeriodKey, [September] FROM rpt.[{dataset}] WHERE _DocumentId = {doc} AND _RowKey = N'R1'"),
                         ("all cells", LongView("v_DocumentCells", doc)), ("cells by permit", LongView("v_DocumentCellsByPermit", doc)),
                     })
            {
                var shown = string.Join("; ", (await QueryAsync(query + " ORDER BY 1"))
                    .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r[0]} {(decimal?)r[1]:0.##}")));
                if (shown != expected)
                {
                    wrong.Add($"{name}: {shown}");
                }
            }

            Assert.True(wrong.Count == 0, $"expected {expected}, but {string.Join(" | ", wrong)}");
        }
        finally
        {
            var docs = _documents.Count == 0 ? 0 : _documents[^1];
            await ExecuteAsync($"DELETE m FROM wf.ApprovedLateColumn AS m JOIN wf.ApprovalState AS a ON a.Id = m.ApprovalStateId WHERE a.DocumentId = {docs}");
            await StatesAsync(docs, 0);
            await CleanupAsync();
        }

        // The long views may leave the row out or give it empty: both months are asked for.
        static string LongView(string view, long doc) => $"""
            SELECT p.PeriodKey, MAX(c.ValueNumeric)
              FROM (VALUES (209901), (209902)) AS p (PeriodKey)
              LEFT JOIN rpt.{view} AS c ON c.DocumentId = {doc} AND c.PeriodKey = p.PeriodKey AND c.RowKey = N'R1' AND c.ColumnCode = N'N_M01'
             GROUP BY p.PeriodKey
            """;
    }
}
