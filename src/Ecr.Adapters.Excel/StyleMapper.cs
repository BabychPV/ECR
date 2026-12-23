using ClosedXML.Excel;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Adapters.Excel;

// ⚠ CA1822 (methods can be made static) is disabled deliberately. Both classes
// are named by the CONSTRUCTOR `ExcelExporter` in the package contract (`05g` §1) and
// live in the container as collaborators. Static methods would make the constructor
// parameters redundant - and both the contract and the ability to replace behavior in
// tests would be lost to save something that does not exist: both classes are stateless and
// created once as a Singleton.
#pragma warning disable CA1822

/// <summary>
/// Transfers template styles (<c>cfg.StyleDef</c>) to ClosedXML formats and back.
/// </summary>
/// <remarks>
/// ⚠ The class is deliberately **dependency-free and stateless**: a style is a pure function
/// of its description. Holding a workbook or cache here would mean two exports running
/// in parallel affect each other.
/// </remarks>
public sealed class StyleMapper
{
    /// <summary>Fill color of computed cells.</summary>
    /// <remarks>
    /// ⚠ A computed cell is marked **visibly**, not only by a lock. The workbook
    /// is edited outside the system, and the person must see that this field is computed even
    /// before trying to change it: on reverse import such an edit
    /// will be rejected (<c>ECR-CELL-4221</c>), and without the mark it would look
    /// like lost work.
    /// </remarks>
    public static XLColor CalculatedFill => XLColor.FromArgb(0xEF, 0xEF, 0xEF);

    /// <summary>Fill color of headers.</summary>
    public static XLColor HeaderFill => XLColor.FromArgb(0xDD, 0xE5, 0xF0);

    /// <summary>Applies a style description to a cell or range.</summary>
    /// <param name="target">The ClosedXML style being changed.</param>
    /// <param name="style">Description from <c>cfg.StyleDef</c>; <c>null</c> - leave untouched.</param>
    /// <remarks>
    /// Each field is applied only when it is set. Substituting a
    /// "default" value for an empty one would wipe a style that the
    /// cell already has from the column or table.
    /// </remarks>
    public void Apply(IXLStyle? target, StyleDef? style)
    {
        if (target is null || style is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(style.FontName))
        {
            target.Font.FontName = style.FontName;
        }

        if (style.FontSize is { } size and > 0)
        {
            target.Font.FontSize = (double)size;
        }

        target.Font.Bold = style.IsBold;
        target.Font.Italic = style.IsItalic;

        if (style.ForegroundArgb is { } foreground)
        {
            target.Font.FontColor = XLColor.FromArgb(foreground);
        }

        if (style.BackgroundArgb is { } background)
        {
            target.Fill.BackgroundColor = XLColor.FromArgb(background);
        }

        if (style.HorizontalAlign is { } horizontal)
        {
            target.Alignment.Horizontal = Horizontal(horizontal);
        }

        if (style.VerticalAlign is { } vertical)
        {
            target.Alignment.Vertical = Vertical(vertical);
        }

        target.Alignment.WrapText = style.WrapText;

        if (!string.IsNullOrWhiteSpace(style.NumberFormat))
        {
            target.NumberFormat.Format = style.NumberFormat;
        }

        ApplyBorders(target, style.BorderJson);
    }

    /// <summary>
    /// Applies the template ROW style to data cells: only SET components (D-393, "row" layer above the column).
    /// </summary>
    /// <remarks>
    /// ⚠ Unlike <see cref="Apply"/> (header/column), bold, italic and wrap are only TURNED ON: a row
    /// style without bold does not reset the column's bold. The row number format is NOT applied: the column display format
    /// (<c>DisplayFormat</c>/<c>Scale</c>) matters more here, otherwise a number in the row would "drift" relative to the column.
    /// </remarks>
    public void ApplyRowStyle(IXLStyle? target, StyleDef? style)
    {
        if (target is null || style is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(style.FontName))
        {
            target.Font.FontName = style.FontName;
        }

        if (style.FontSize is { } size and > 0)
        {
            target.Font.FontSize = (double)size;
        }

        if (style.IsBold)
        {
            target.Font.Bold = true;
        }

        if (style.IsItalic)
        {
            target.Font.Italic = true;
        }

        if (style.ForegroundArgb is { } foreground)
        {
            target.Font.FontColor = XLColor.FromArgb(foreground);
        }

        if (style.BackgroundArgb is { } background)
        {
            target.Fill.BackgroundColor = XLColor.FromArgb(background);
        }

        if (style.HorizontalAlign is { } horizontal)
        {
            target.Alignment.Horizontal = Horizontal(horizontal);
        }

        if (style.VerticalAlign is { } vertical)
        {
            target.Alignment.Vertical = Vertical(vertical);
        }

        if (style.WrapText)
        {
            target.Alignment.WrapText = true;
        }

        ApplyBorders(target, style.BorderJson);
    }

    /// <summary>Sets the column display format.</summary>
    /// <param name="target">The ClosedXML style.</param>
    /// <param name="displayFormat">Format from <c>ColumnDef.DisplayFormat</c>.</param>
    /// <param name="scale">Number of decimal places; used if there is no format.</param>
    /// <remarks>
    /// ⚠ Display precision is taken from <c>Scale</c>, not "whatever comes out".
    /// A number shown with a different number of places than in the system is read
    /// as a discrepancy during reconciliation - and people start looking for it.
    /// </remarks>
    public void ApplyNumberFormat(IXLStyle? target, string? displayFormat, byte? scale)
    {
        if (target is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(displayFormat))
        {
            target.NumberFormat.Format = displayFormat;
            return;
        }

        // ✎ AN-70 (human rule 02.11): scale ≤ MaxPaddedScale - cell format, zero-padded to scale;
        // a larger scale is STORAGE precision (Land: 16), not a format: "0.0000000000000000" would show "3.0000000000000000".
        // Such a column stays in the "General" format (shortest representation, no rounding to scale) - like the client
        // grid (`shared/format/number.ts`, `MaxPaddedScale`).
        // ✎ 2026-12-23 (human: "calculations show full precision"): the scale only PADS zeros, it must not cut the digits the
        // cell holds - "0.00" showed 12.3456 as 12.35. "0.00#############": two places always, then every further digit up to
        // Excel's 15 significant digits (so 0.1+0.2 reads 0.30, 1E-9 reads 0.000000001, 12 reads 12.00). Scale 0 pads nothing:
        // the format stays "General", like the grid (`displayPaddingOf`). One style per column, not per cell.
        if (scale is { } digits && digits is >= 1 and <= MaxPaddedScale)
        {
            target.NumberFormat.Format = "0." + new string('0', digits) + new string('#', MaxShownDecimals - digits);
        }
    }

    /// <summary>Decimal places a padded column format can show (zeros up to the scale, then optional <c>#</c>).</summary>
    public const int MaxShownDecimals = 15;

    /// <summary>
    /// Largest column <c>Scale</c> read as a format (zero padding). Mirrors the client's
    /// <c>MaxPaddedScale</c> (<c>src/Ecr.Web/src/shared/format/number.ts</c>) - one rule for the grid and the workbook.
    /// </summary>
    public const byte MaxPaddedScale = 6;

    /// <summary>Applies the conditional formatting result (FR-2.6/2.7) to a cell.</summary>
    /// <remarks>Only set components: a theme color (<c>null</c>) leaves the column color.</remarks>
    public void ApplyConditional(IXLStyle? target, Ecr.Application.Templates.CellFormatDto? format)
    {
        if (target is null || format is null)
        {
            return;
        }

        if (format.BackgroundHex is { } background)
        {
            target.Fill.BackgroundColor = XLColor.FromHtml(background);
        }

        if (format.ForegroundHex is { } foreground)
        {
            target.Font.FontColor = XLColor.FromHtml(foreground);
        }

        if (format.IsBold)
        {
            target.Font.Bold = true;
        }

        // CELL-STYLE L6: the "stale cell" hatch (like the original's lightTrellis). The fill, if set,
        // stays as the hatch background; the hatch is drawn in gray.
        if (format.Pattern == Ecr.Domain.Entities.Configuration.ConditionalFormatRule.PatternHatch)
        {
            if (format.BackgroundHex is null)
            {
                target.Fill.BackgroundColor = XLColor.White;
            }

            target.Fill.PatternType = XLFillPatternValues.LightTrellis;
            target.Fill.PatternColor = XLColor.FromHtml("#808080");
        }
    }

    /// <summary>
    /// Applies user cell styling (fill/text color/bold, CELL-STYLE L3b)
    /// on top of the column style and BEFORE conditional formatting.
    /// </summary>
    /// <remarks>
    /// ⚠ The same shape and semantics of components as in <see cref="ApplyConditional"/>: only set ones; bold
    /// is only turned on (<c>IsBold = false</c> means "not set", not "remove column bold").
    /// An incorrect color is dropped silently - export does not fail over styling (the database has a CHECK on <c>#rrggbb</c>).
    /// </remarks>
    public void ApplyUserStyle(IXLStyle? target, Ecr.Application.Templates.CellFormatDto? format)
    {
        if (target is null || format is null)
        {
            return;
        }

        if (format.BackgroundHex is { } background && IsHex(background))
        {
            target.Fill.BackgroundColor = XLColor.FromHtml(background);
        }

        if (format.ForegroundHex is { } foreground && IsHex(foreground))
        {
            target.Font.FontColor = XLColor.FromHtml(foreground);
        }

        if (format.IsBold)
        {
            target.Font.Bold = true;
        }
    }

    private static bool IsHex(string value)
    {
        if (value.Length != 7 || value[0] != '#')
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Marks a cell as computed by the system.</summary>
    public void MarkCalculated(IXLStyle? target)
    {
        if (target is null)
        {
            return;
        }

        target.Fill.BackgroundColor = CalculatedFill;
        target.Protection.Locked = true;
    }

    /// <summary>Styles the header.</summary>
    public void MarkHeader(IXLStyle? target)
    {
        if (target is null)
        {
            return;
        }

        target.Font.Bold = true;
        target.Fill.BackgroundColor = HeaderFill;
        target.Alignment.WrapText = true;
        target.Border.BottomBorder = XLBorderStyleValues.Thin;
    }

    /// <summary>Borders from <c>BorderJson</c>.</summary>
    /// <remarks>
    /// Format - <c>{"top":1,"right":1,"bottom":2,"left":1}</c>, where the number is the
    /// thickness: 0 none, 1 thin, 2 medium, 3 thick. An unrecognized value
    /// is ignored: an invented border is worse than a missing one, because it looks like a decision
    /// by whoever configured the template.
    /// </remarks>
    private static void ApplyBorders(IXLStyle target, string? borderJson)
    {
        if (string.IsNullOrWhiteSpace(borderJson))
        {
            return;
        }

        Dictionary<string, int>? borders;

        try
        {
            borders = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(borderJson);
        }
        catch (System.Text.Json.JsonException)
        {
            // ⚠ Corrupted style JSON does not fail the document export. A workbook without a
            // border stays readable; an exception here would cost the whole
            // operation over styling.
            return;
        }

        if (borders is null)
        {
            return;
        }

        foreach (var (side, weight) in borders)
        {
            var border = Border(weight);

            switch (side.ToUpperInvariant())
            {
                case "TOP":
                    target.Border.TopBorder = border;
                    break;
                case "RIGHT":
                    target.Border.RightBorder = border;
                    break;
                case "BOTTOM":
                    target.Border.BottomBorder = border;
                    break;
                case "LEFT":
                    target.Border.LeftBorder = border;
                    break;
                default:
                    break;
            }
        }
    }

    private static XLBorderStyleValues Border(int weight) => weight switch
    {
        1 => XLBorderStyleValues.Thin,
        2 => XLBorderStyleValues.Medium,
        >= 3 => XLBorderStyleValues.Thick,
        _ => XLBorderStyleValues.None,
    };

    private static XLAlignmentHorizontalValues Horizontal(byte value) => value switch
    {
        1 => XLAlignmentHorizontalValues.Center,
        2 => XLAlignmentHorizontalValues.Right,
        3 => XLAlignmentHorizontalValues.Justify,
        _ => XLAlignmentHorizontalValues.Left,
    };

    private static XLAlignmentVerticalValues Vertical(byte value) => value switch
    {
        1 => XLAlignmentVerticalValues.Center,
        2 => XLAlignmentVerticalValues.Bottom,
        _ => XLAlignmentVerticalValues.Top,
    };
}
#pragma warning restore CA1822
