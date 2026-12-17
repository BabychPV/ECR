using Ecr.Application.Common;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Documents.Sources;

/// <summary>✎ no-hardcode-templates PR9d: шаблон, документ якого читає документ-споживач напряму.</summary>
/// <param name="TemplateId">Шаблон-джерело.</param>
/// <param name="TemplateCode">Його код (фільтр <c>templateCode</c> переліку документів).</param>
public sealed record DocumentSourceTemplateDto(int TemplateId, string TemplateCode);

/// <summary>
/// ✎ no-hardcode-templates PR9d (людина 14.12: «надалі ми не маємо мати хардкоду»): шаблони-джерела документа — з графа
/// залежностей (ребра DOCVALUE <c>cfg.FormulaDependency</c> формул шаблону й методологій), а не з коду шаблону в клієнті.
/// «Відкрити джерело» в панелі проблем шукає документ року саме цих шаблонів.
/// </summary>
/// <remarks>
/// Лише прямі ребра (<see cref="TemplateDependency.Direct"/>): документ-джерело читають напряму, тож його й відкривати.
/// Порядок — за Id шаблону (детермінований). Право — <c>Document.View</c>; невидимий документ — 404 (як картка).
/// </remarks>
public sealed class GetDocumentSourceTemplatesHandler(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IDocumentStore documents,
    IDependencyGraphProvider graph)
{
    /// <summary>Право на перегляд документа.</summary>
    public const string Permission = GetCalculationIssuesHandler.Permission;

    /// <summary>Шаблони-джерела документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="Errors.NotFoundException"><c>ECR-DOC-0404</c> — документ невидимий чи не існує.</exception>
    public async Task<IReadOnlyList<DocumentSourceTemplateDto>> HandleAsync(long documentId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        var templateId = await documents.FindTemplateIdAsync(documentId, ct).ConfigureAwait(false)
                         ?? throw DocumentVisibility.NotFound(documentId);
        return Of(await graph.GetAsync(ct).ConfigureAwait(false), templateId);
    }

    /// <summary>Шаблони, документи яких шаблон-споживач читає напряму (чиста функція — тести).</summary>
    /// <param name="snapshot">Граф залежностей.</param>
    /// <param name="consumerTemplateId">Шаблон-споживач.</param>
    public static IReadOnlyList<DocumentSourceTemplateDto> Of(DependencyGraphSnapshot snapshot, int consumerTemplateId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var codes = snapshot.Nodes
            .Where(n => n.Ref.Kind == DependencyNodeKind.Template)
            .GroupBy(n => n.Ref.Id)
            .ToDictionary(g => g.Key, g => g.First().Code);
        return [.. snapshot.TemplateDependencies
            .Where(d => d.Direct && d.ConsumerTemplateId == consumerTemplateId && d.SourceTemplateId != consumerTemplateId)
            .Select(d => d.SourceTemplateId)
            .Distinct()
            .Order()
            .Where(codes.ContainsKey)
            .Select(id => new DocumentSourceTemplateDto(id, codes[id]))];
    }
}
