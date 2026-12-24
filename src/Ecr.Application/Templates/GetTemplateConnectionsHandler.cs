// src/Ecr.Application/Templates/GetTemplateConnectionsHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Templates;

/// <summary>
/// fx-publish-connects-columns: what the publication of a version would connect; the dialog asks before the press. Permission of the
/// publication.
/// </summary>
public sealed class GetTemplateConnectionsHandler(
    TemplateOutputConnector connector,
    IRepository<TemplateVersion, int> versions,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Reads the plan; changes nothing.</summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.NotFoundException">There is no such version.</exception>
    public async Task<TemplateConnectionsDto> HandleAsync(int templateVersionId, CancellationToken ct)
    {
        await ListTemplatesHandler
            .RequireAsync(access, currentUser, PublishTemplateVersionHandler.Permission, ct)
            .ConfigureAwait(false);
        _ = await versions.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        return (await connector.PlanAsync(templateVersionId, ct).ConfigureAwait(false)).ToDto();
    }
}
