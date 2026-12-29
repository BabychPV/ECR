using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using NSubstitute;

namespace Ecr.TestKit;

/// <summary>Rights to documents and sheets for a substituted access service: every document is open, a sheet is closed by a deny of its number.</summary>
public static class ReadableSheets
{
    /// <summary>Number of the sheet <c>F1</c> in the template of <see cref="Arrange"/>.</summary>
    public const int F1 = 901;

    /// <summary>Number of the sheet <c>F2</c>.</summary>
    public const int F2 = 902;

    /// <summary>Arranges the two reads about many documents.</summary>
    /// <param name="access">Substitute.</param>
    /// <param name="projectId">Project of the documents.</param>
    /// <param name="closedDocuments">Documents the person does not see.</param>
    public static void Arrange(IAccessDecisionService access, int projectId, params long[] closedDocuments)
    {
        ArgumentNullException.ThrowIfNull(access);
        access.CanReadDocumentsAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(
                id => id, id => closedDocuments.Contains(id) ? EditDecision.Deny(EditDenyReason.NoGrant) : EditDecision.Allow()));
        access.ReadScopesAsync(Arg.Any<AccessProfile>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().ToDictionary(
                id => id, _ => DocumentReadScope.For(call.Arg<AccessProfile>(), projectId, TwoSheets())));
    }

    private static TemplateVersionSnapshot TwoSheets()
        => new(
            1, PresentationRevision: 1, Sheets: [Sheet("F1", F1), Sheet("F2", F2)],
            ColumnsById: new Dictionary<int, ColumnDef>(), RowsByKey: new Dictionary<(int, string), RowDef>());

    private static SheetDef Sheet(string code, int id)
    {
        var sheet = new SheetDef(1, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), id);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(sheet, id);
        return sheet;
    }
}
