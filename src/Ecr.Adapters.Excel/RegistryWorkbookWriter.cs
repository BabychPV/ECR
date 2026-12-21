// src/Ecr.Adapters.Excel/RegistryWorkbookWriter.cs
using System.Globalization;
using ClosedXML.Excel;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Adapters.Excel;

/// <summary>Registry export workbook (RT-16): one flat sheet per registry, header - column codes.</summary>
/// <remarks>
/// ⛔ A number is written as a NUMBER only when Excel's <c>double</c> holds it without loss; otherwise - as text
/// of the server row (D-30). <c>decimal(34,16)</c> has up to 34 significant digits, <c>double</c> - 15–17: a number
/// always written as a number would be silently truncated, and a repeated import would change the registry.
/// <para>
/// ⚠ A temporary FILE, not a <c>MemoryStream</c>: the workbook of a large registry is not held in memory as a whole.
/// </para>
/// </remarks>
public sealed class RegistryWorkbookWriter : IRegistryWorkbookWriter
{
    /// <summary>Date format in the workbook: ISO, the same in any locale.</summary>
    public const string DateFormat = "yyyy-mm-dd";

    /// <summary>Longest sheet name in Excel.</summary>
    private const int MaxSheetName = 31;

    /// <summary>A workbook with a single sheet.</summary>
    /// <param name="workbook">Columns and rows.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<Stream> WriteAsync(RegistryWorkbook workbook, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        return WriteAsync([workbook], ct);
    }

    /// <inheritdoc/>
    public async Task<Stream> WriteAsync(IReadOnlyList<RegistryWorkbook> sheets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        if (sheets.Count == 0)
        {
            throw new ArgumentException("Книга без аркушів.", nameof(sheets));
        }

        using var book = new XLWorkbook();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var workbook in sheets)
        {
            ArgumentNullException.ThrowIfNull(workbook);
            Fill(book.AddWorksheet(UniqueSheetName(workbook.SheetName, names)), workbook, ct);
        }

        var output = new FileStream(
            Path.Combine(Path.GetTempPath(), $"ecr-registry-{Guid.NewGuid():N}.xlsx"),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 64 * 1024,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);

        try
        {
            book.SaveAs(output);
            output.Position = 0;
        }
        catch
        {
            await output.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return output;
    }

    /// <summary>Header and rows of one sheet.</summary>
    private static void Fill(IXLWorksheet sheet, RegistryWorkbook workbook, CancellationToken ct)
    {
        for (var c = 0; c < workbook.Columns.Count; c++)
        {
            sheet.Cell(1, c + 1).Value = workbook.Columns[c].Header;
        }

        sheet.Row(1).Style.Font.Bold = true;
        sheet.SheetView.FreezeRows(1);

        for (var r = 0; r < workbook.Rows.Count; r++)
        {
            ct.ThrowIfCancellationRequested();
            var row = workbook.Rows[r];
            for (var c = 0; c < workbook.Columns.Count && c < row.Count; c++)
            {
                Write(sheet.Cell(r + 2, c + 1), row[c], workbook.Columns[c].Kind);
            }
        }

        if (workbook.Columns.Count > 0)
        {
            sheet.Columns(1, workbook.Columns.Count).AdjustToContents(1, 1);
        }
    }

    /// <summary>A cell by column type; an unparsable value is written as text, as is.</summary>
    private static void Write(IXLCell cell, string? value, CellDataType kind)
    {
        if (value is null)
        {
            return;
        }

        switch (kind)
        {
            case CellDataType.Int or CellDataType.Decimal
                when decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                     && IsExactInDouble(number):
                cell.Value = (double)number;
                break;

            case CellDataType.Date
                when DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                cell.Value = date.ToDateTime(TimeOnly.MinValue);
                cell.Style.DateFormat.Format = DateFormat;
                break;

            case CellDataType.Bool when bool.TryParse(value, out var flag):
                cell.Value = flag;
                break;

            default:
                // ⚠ The string is written as TEXT (ClosedXML ≥ 0.100 does not guess the type): "00123" or "1E5" will not become a number.
                cell.Value = value;
                break;
        }
    }

    /// <summary>Whether <c>double</c> returns the same <c>decimal</c> (including the 15-digit Excel representation).</summary>
    internal static bool IsExactInDouble(decimal value)
    {
        var asDouble = (double)value;
        return decimal.TryParse(
                   asDouble.ToString("R", CultureInfo.InvariantCulture),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out var back)
               && back == value
               && decimal.TryParse(
                   asDouble.ToString("G15", CultureInfo.InvariantCulture),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out var shown)
               && shown == value;
    }

    /// <summary>
    /// A sheet name not yet present in the workbook (Excel is case-insensitive): two codes identical in the first
    /// 31 characters get the suffix <c>~2</c>, <c>~3</c>... - otherwise ClosedXML would reject the whole workbook.
    /// </summary>
    private static string UniqueSheetName(string name, HashSet<string> taken)
    {
        var baseName = SheetName(name);
        var candidate = baseName;
        for (var n = 2; !taken.Add(candidate); n++)
        {
            var suffix = "~" + n.ToString(CultureInfo.InvariantCulture);
            candidate = (baseName.Length + suffix.Length <= MaxSheetName ? baseName : baseName[..(MaxSheetName - suffix.Length)]) + suffix;
        }

        return candidate;
    }

    /// <summary>Sheet name: without characters forbidden by Excel and no longer than 31.</summary>
    private static string SheetName(string name)
    {
        var clean = new string([.. (string.IsNullOrWhiteSpace(name) ? "Registry" : name)
            .Select(ch => ch is '\\' or '/' or '?' or '*' or '[' or ']' or ':' ? '_' : ch)]);
        return clean.Length <= MaxSheetName ? clean : clean[..MaxSheetName];
    }
}
