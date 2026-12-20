using Ecr.Application.Ports;
using Ecr.Application.Registries.Deletion;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): safe registry deletion in two steps — archive (reversible) and final deletion
/// of an unused archived registry. A separate controller, not one more constructor parameter of
/// <see cref="RegistriesController"/>: a rare administrative action, its own handler. Right <c>Registry.Delete</c>
/// (global, among built-in roles only SystemAdministrator).
/// </summary>
[ApiController]
[Route("api/v1/registries")]
[Authorize]
public sealed class RegistryDeletionController(RegistryDeletionHandler deletion) : ControllerBase
{
    /// <summary>Archived registries (they are not in the general list). Right <c>Registry.Delete</c>.</summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("archived")]
    [ProducesResponseType<IReadOnlyList<ArchivedRegistryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<ArchivedRegistryDto>>> Archived(CancellationToken ct)
        => Ok(await deletion.ListArchivedAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Попередній перегляд архівування й видалення: власні рядки довідника (записи, значення, ключі, зв'язки, поля,
    /// правила, чернетка, історія) і посилання, що заважають (колонки шаблонів будь-якої версії, поля шапки, поля інших
    /// довідників, ребра використання, скрипти методологій за компільованими кодами, вирази, зв'язки документа-джерела,
    /// зовнішні джерела й ключі, дозволи, дані документів, системні довідники). Право <c>Registry.Delete</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}/deletion-preview")]
    [ProducesResponseType<RegistryDeletionPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryDeletionPreviewDto>> DeletionPreview(string code, CancellationToken ct)
        => Ok(await deletion.PreviewAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Крок 1: архівує невикористаний довідник — зникає з переліків вибору й редакторів, нові прив'язки відмовляють,
    /// дані й історія лишаються. Причина обов'язкова (<c>422 ECR-REG-0422</c>); відмова <c>409 ECR-REG-0409</c>:
    /// <c>registryAlreadyArchived</c>, <c>registrySystem</c>, <c>registryInUse</c>. Подія безпеки <c>RegistryArchived</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/archive")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Archive(string code, [FromBody] RegistryArchiveRequest request, CancellationToken ct)
    {
        await deletion.ArchiveAsync(code, request, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Повертає довідник з архіву. Причина обов'язкова; відмова <c>409</c>: <c>registryNotArchived</c>,
    /// <c>registrySystem</c>. Подія безпеки <c>RegistryRestored</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/restore")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Restore(string code, [FromBody] RegistryArchiveRequest request, CancellationToken ct)
    {
        await deletion.RestoreAsync(code, request, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Крок 2: видаляє АРХІВОВАНИЙ невикористаний довідник остаточно — незворотно. Тіло — набраний код (точний збіг) і
    /// причина (<c>422 ECR-REG-0422</c>: <c>purgeCodeMismatch</c>, <c>deletionReasonRequired</c>). Блокери перевіряються
    /// знову в транзакції видалення; відмова <c>409 ECR-REG-0409</c>: <c>registryNotArchived</c>, <c>registrySystem</c>,
    /// <c>registryInUse</c>, <c>registryChangedDuringPurge</c>. Історія темпоральних таблиць і журнали лишаються.
    /// Подія безпеки <c>RegistryDeleted</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Typed code and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/purge")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Purge(string code, [FromBody] PurgeRegistryRequest request, CancellationToken ct)
    {
        await deletion.PurgeAsync(code, request, ct).ConfigureAwait(false);
        return NoContent();
    }
}
