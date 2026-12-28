using ClosedXML.Excel;
using Ecr.Application.Documents;

namespace Ecr.Adapters.Excel;

/// <summary>
/// The marks of the page in the workbook: comments on the cells and on the labels of the rows, and the words of the year export in the header of
/// a column with old results. The values stay as they are, for reverse import too.
/// </summary>
internal static class ExportNotes
{
    /// <summary>Writes the marks. Called before the fingerprints are taken: they hold the text of the headers.</summary>
    /// <param name="workbook">Workbook.</param>
    /// <param name="blocks">Its tables.</param>
    /// <param name="marks">Marks.</param>
    public static void Write(XLWorkbook workbook, IReadOnlyList<ExcelTableBlock> blocks, ExportMarks marks)
    {
        if (marks.IsEmpty)
        {
            return;
        }

        var typed = marks.Typed.ToLookup(c => c.TableInstanceId);
        var divided = marks.Divided.ToLookup(c => c.TableInstanceId);
        var lateRows = marks.LateRows.ToLookup(r => r.TableInstanceId, r => r.RowKey);
        var outOfDate = marks.OutOfDate.ToLookup(c => c.TableInstanceId, c => c.ColumnDefId);
        foreach (var block in blocks)
        {
            var id = block.TableInstanceId;
            if (!typed.Contains(id) && !divided.Contains(id) && !lateRows.Contains(id) && !outOfDate.Contains(id))
            {
                continue;
            }

            var worksheet = workbook.Worksheet(block.SheetName);
            var rows = block.Rows.ToDictionary(r => r.RowKey, r => r.Number, StringComparer.Ordinal);
            var columns = block.Columns.ToDictionary(c => c.ColumnDefId, c => c.Number);
            foreach (var column in outOfDate[id].Where(columns.ContainsKey))
            {
                var header = worksheet.Cell(block.HeaderRow, columns[column]);
                header.Value = $"{header.GetString()} ({marks.Texts.OutOfDate})";
            }

            // The label of a row stands right of the data columns.
            foreach (var row in lateRows[id].Where(rows.ContainsKey))
            {
                Note(worksheet.Cell(rows[row], block.Columns.Count + 1), marks.Texts.LateRow);
            }

            foreach (var cell in typed[id].Concat(divided[id]).Distinct().Where(c => rows.ContainsKey(c.RowKey) && columns.ContainsKey(c.ColumnDefId)))
            {
                var texts = new[]
                {
                    marks.Typed.Contains(cell) ? marks.Texts.Typed : null, marks.Divided.Contains(cell) ? marks.Texts.Divided : null,
                };
                Note(worksheet.Cell(rows[cell.RowKey], columns[cell.ColumnDefId]), string.Join(Environment.NewLine, texts.OfType<string>()));
            }
        }
    }

    private static void Note(IXLCell cell, string text)
    {
        var comment = cell.CreateComment();

        // Otherwise the account the service runs under.
        comment.Author = "ECR";
        comment.AddText(text);
    }
}
