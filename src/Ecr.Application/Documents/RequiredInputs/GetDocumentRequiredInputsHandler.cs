// src/Ecr.Application/Documents/RequiredInputs/GetDocumentRequiredInputsHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Documents.RequiredInputs;

/// <summary>
/// ✎ perf-missing-inputs-panel: <c>GET /documents/{id}/required-inputs?periodKey=</c> — порожні обов'язкові входи методологій
/// УСІХ видимих таблиць документа за період одним запитом (панель «бракує даних», лічильник «Submit», F8).
/// </summary>
public sealed class GetDocumentRequiredInputsHandler(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IRowStore rowStore,
    GetRequiredInputsHandler perTable)
{
    /// <summary>Перелік за всіма таблицями документа в періоді.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період (той самий, що в <c>GET …/tables</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<DocumentRequiredInputsDto> HandleAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, "Document.View", ct)
            .ConfigureAwait(false);
        await DocumentVisibility
            .RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, "Document.View", ct)
            .ConfigureAwait(false);

        var period = new Domain.ValueObjects.PeriodKey(periodKey);
        var readable = (await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false)).InPeriod(period);
        var instances = await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false);

        var tables = new List<RequiredInputsDto>();
        foreach (var instance in instances.Where(i => readable.CanReadTable(i.TableDefId)))
        {
            tables.Add(await perTable.HandleAsync(documentId, instance.TableInstanceId, ct).ConfigureAwait(false));
        }

        return new DocumentRequiredInputsDto(periodKey, tables);
    }
}

/// <summary>✎ perf-missing-inputs-panel: порожні обов'язкові входи всіх видимих таблиць документа за період.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Tables">Перелік кожної видимої таблиці (і без знахідок — тоді <c>Cells</c> порожній).</param>
public sealed record DocumentRequiredInputsDto(int PeriodKey, IReadOnlyList<RequiredInputsDto> Tables);
