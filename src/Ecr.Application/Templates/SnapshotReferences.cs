// src/Ecr.Application/Templates/SnapshotReferences.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Ast;

namespace Ecr.Application.Templates;

/// <summary>The column a reference names, by the rule of the calculation (<c>ReferenceResolver</c>), for the checks of types and units.</summary>
internal static class SnapshotReferences
{
    /// <summary>
    /// The column; <c>null</c> - there is none: the resolver has said so already. Without a table it is a column of the table of the formula, a table without
    /// a sheet is of the sheet of the formula. An expression without a table (<paramref name="ownTableDefId"/> is <c>null</c>) is looked up in all of them.
    /// </summary>
    /// <param name="snapshot">Structure of the version.</param>
    /// <param name="reference">The reference.</param>
    /// <param name="ownTableDefId">Table that holds the expression.</param>
    public static ColumnDef? Column(TemplateVersionSnapshot snapshot, CellReferenceNode reference, int? ownTableDefId)
    {
        var sheets = snapshot.Sheets.AsEnumerable();
        if (reference.SheetCode is { } sheetCode)
        {
            // The code of a table is not unique among sheets: the sheet that is named decides.
            sheets = sheets.Where(s => string.Equals(s.Code, sheetCode, StringComparison.OrdinalIgnoreCase));
        }
        else if (ownTableDefId is { } own && sheets.Any(s => s.Tables.Any(t => t.Id == own)))
        {
            sheets = sheets.Where(s => s.Tables.Any(t => t.Id == own));
        }

        return PublishChecks.LiveTables(sheets)
            .Where(t => reference.TableCode is { } tableCode
                ? string.Equals(t.Code, tableCode, StringComparison.OrdinalIgnoreCase)
                : ownTableDefId is null || t.Id == ownTableDefId)
            .SelectMany(t => t.Columns)
            .FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, reference.ColumnSelector, StringComparison.OrdinalIgnoreCase));
    }
}
