using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Validation;

/// <summary>
/// The refusal of a submission lists rows and columns without their table, all of the submitted sheet. A comparison with another sheet says where
/// the other number is.
/// </summary>
internal static class OtherSheetNote
{
    /// <summary>The findings, each with the place of the other number if that is not in the submitted sheet.</summary>
    /// <param name="findings">What the comparisons found.</param>
    /// <param name="snapshot">Template version.</param>
    /// <param name="ownTables">Tables of the submitted sheet.</param>
    /// <param name="language">Language of the person.</param>
    public static IReadOnlyList<ValidationMessage> Add(
        IReadOnlyList<ValidationMessage> findings, TemplateVersionSnapshot snapshot, IReadOnlyCollection<int> ownTables, string language)
        => [.. findings.Select(finding =>
        {
            var other = !ownTables.Contains(finding.TableDefId) ? finding.TableDefId
                : finding.SourceTableDefId is { } source && !ownTables.Contains(source) ? source
                : (int?)null;
            if (other is null || snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => t.Id == other)) is not { } sheet)
            {
                return finding;
            }

            var table = sheet.Tables.First(t => t.Id == other);
            var note = ValidationMessageTemplates.Render(ValidationMessageTemplates.CheckOtherSheet, language, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["table"] = table.NameL10n.Get(language) ?? table.Code,
                ["sheet"] = sheet.NameL10n.Get(language) ?? sheet.Code,
            });
            return finding with { Message = $"{finding.Message} {note}" };
        })];
}
