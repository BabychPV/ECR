using Ecr.Application.Common;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Registries: list, entries, editing, validity window.</summary>
[ApiController]
[Route("api/v1/registries")]
[Authorize]
public sealed class RegistriesController(
    ListRegistriesHandler listRegistries,
    GetDocumentLookupTargetsHandler documentTargets,
    CreateRegistryHandler createRegistry,
    GetRegistryEntriesHandler getEntries,
    UpsertRegistryEntryHandler upsert,
    GetRegistryEntryHandler getEntry,
    SetEntryValidityHandler setValidity,
    SwitchRegistrySourceHandler switchSource,
    GetRegistryDefinitionHandler getDefinition,
    SaveRegistryDefinitionHandler saveDefinition,
    DeleteRegistryEntryHandler deleteEntry,
    GetRegistryHistoryHandler getHistory,
    GetRegistryUsageHandler getUsage,
    GetRegistryEntryUsageHandler getEntryUsage,
    GetRegistryDefinitionDraftHandler getDraft,
    SaveRegistryDefinitionDraftHandler saveDraft,
    PublishRegistryDefinitionHandler publish,
    DiscardRegistryDefinitionDraftHandler discardDraft,
    ImportRegistryEntriesHandler importEntries,
    IConfiguration configuration,
    GetRegistryTargetHandler getTarget,
    RegistryWriteRetry retry,
    GetSystemRegistryCodesHandler systemCodes) : ControllerBase
{
    /// <summary>
    /// ✎ no-hardcode-templates PR9: codes of system registries by role (gas composition, NAE, regions, districts…) — the client does not keep
    /// registry codes in code. Any authenticated user: the code does not reveal registry entries.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("system-codes")]
    [ProducesResponseType<IReadOnlyList<SystemRegistryCodeDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<SystemRegistryCodeDto>>> SystemCodes(CancellationToken ct)
        => Ok(await systemCodes.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Minimal information about a Lookup TARGET registry by Id — for showing the current target of a column or header field that is not
    /// in the list (<c>unlisted</c>). Right <c>Registry.View</c> or the <c>Read</c> grant on this registry.
    /// </summary>
    /// <remarks>
    /// ⛔ S18: a nonexistent Id and a forbidden registry give ONE <c>404 ECR-REG-0404</c> (the response contains only the passed Id);
    /// without the right and without the grant — <c>403</c> equally for an existing and a nonexistent Id.
    /// </remarks>
    /// <param name="id">Registry identifier (<c>lookupRegistryDefId</c> of the column or field).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("by-id/{id:int}")]
    [ProducesResponseType<RegistryTargetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryTargetDto>> Target(int id, CancellationToken ct)
        => Ok(await getTarget.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>List of registries. Right <c>Registry.View</c>.</summary>
    /// <param name="includePermitHeaders">
    /// <c>true</c> - additionally return the header registries of published permit types (code <c>PRM_</c> + type code) as a Lookup target
    /// of a header field and a template column. Same rights; by default these registries are hidden.
    /// </param>
    /// <param name="documentId">
    /// Only the Lookup targets of this document (columns and header) that the reader may choose: the right is <c>Registry.View</c> (global or from
    /// a role on the document's project) or a grant; without description fields and counters. An invisible document is 404.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<RegistryDefDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<RegistryDefDto>>> List(
        [FromQuery] bool includePermitHeaders, [FromQuery] long? documentId, CancellationToken ct)
        => Ok(documentId is { } document
            ? await documentTargets.HandleAsync(document, includePermitHeaders, ct).ConfigureAwait(false)
            : await listRegistries.HandleAsync(includePermitHeaders, ct).ConfigureAwait(false));

    /// <summary>
    /// Creates a container registry, without any field. Right
    /// <c>Registry.EditDefinition</c>.
    /// </summary>
    /// <param name="dto">Code, name in the catalog languages and temporality.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Fields are created by a SEPARATE action — the same <c>PUT …/{code}/definition</c>
    /// that already edits an existing registry (`FR-8.12`). A registry without any field
    /// violates nothing: the key field requirement is checked only when
    /// saving the definition, when there are already fields to check.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<RegistryDefDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create([FromBody] CreateRegistryDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var created = await createRegistry
            .HandleAsync(dto.Code, dto.NameL10n, dto.IsTemporal, ct)
            .ConfigureAwait(false);

        return CreatedAtAction(nameof(Definition), new { code = created.Code }, created);
    }

    /// <summary>
    /// Registry entries as of a date. Right <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="asOf">Period date.</param>
    /// <param name="parentEntryId">Selected parent entry for the cascade.</param>
    /// <param name="documentId">
    /// The document whose header an entry is chosen for: the list is narrowed to entries valid in the project window of the document
    /// (active, valid at least one day of the window), and <paramref name="asOf"/> is not needed. An invisible document is 404.
    /// </param>
    /// <param name="level">
    /// HSE401: hierarchical registry level code (<c>level=</c> from the column filter) — only entries of this level.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="accessDocumentId">
    /// The document whose cell an entry is chosen for: the <c>Registry.View</c> right is also taken from the role on its project. The set of entries
    /// does not change (unlike <paramref name="documentId"/>) — <paramref name="asOf"/> applies. An invisible document is 404.
    /// </param>
    /// <remarks>
    /// <paramref name="asOf"/> is mandatory by meaning: registries are temporal,
    /// and the "current" set of entries depends on the period date, not on "today".
    /// Silently substituting today's date would give different numbers when
    /// recalculating an old period.
    /// </remarks>
    [HttpGet("{code}/entries")]
    [ProducesResponseType<IReadOnlyList<RegistryEntryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<RegistryEntryDto>>> Entries(
        string code,
        [FromQuery] DateOnly asOf,
        [FromQuery] long? parentEntryId,
        [FromQuery] long? documentId,
        [FromQuery] string? level,
        CancellationToken ct,
        [FromQuery] long? accessDocumentId = null)
        => Ok(await getEntries.HandleAsync(code, asOf, parentEntryId, documentId, level, ct, accessDocumentId).ConfigureAwait(false));

    /// <summary>
    /// Full registry definition for the builder. Right <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Fields, relations, rules and mapping — in ONE response (<c>FR-8.12</c>).
    /// They describe one object and are read together; four requests would give
    /// four different points in time on one screen.
    /// </remarks>
    [HttpGet("{code}/definition")]
    [ProducesResponseType<RegistryDefinitionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryDefinitionDto>> Definition(
        string code, CancellationToken ct)
        => Ok(await getDefinition.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Saves and immediately publishes the registry definition: fields and rules. Rights
    /// <c>Registry.EditDefinition</c> and <c>Registry.Publish</c> (`BE-24`: without the
    /// second the route would bypass publishing a draft).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="dto">Full state of the definition after the edit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ The FULL state is accepted, not a set of edits. A registry definition is
    /// a few dozen fields and a handful of rules; a partial edit would require the
    /// client to keep a list of what it changed, and the first mistake in that
    /// list would produce a divergence visible only a year later.
    /// </remarks>
    [HttpPut("{code}/definition")]
    [ProducesResponseType<RegistryDefinitionVersionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SaveDefinition(
        string code, [FromBody] SaveRegistryDefinitionDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        // ⛔ FR-8.12 (debt): `If-Match` = the `definitionVersion` the person saw is REQUIRED:
        // missing — `422 ECR-REQ-0422` (`definitionVersionRequired`), someone else's version — `409 ECR-REG-0409`
        // (`definitionChanged`). The header is read manually, as in other endpoints.
        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();
        var version = await saveDefinition.HandleAsync(code, dto, ct, ifMatch).ConfigureAwait(false);

        // The new definition version is returned: it distinguishes "saved" from
        // "saved and nothing changed" for someone who opened the screen a second time.
        return Ok(new RegistryDefinitionVersionResponse(version));
    }

    /// <summary>Registry definition draft, if any. Right <c>Registry.View</c> (`BE-24`).</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}/definition/draft")]
    [ProducesResponseType<RegistryDefinitionDraftStateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryDefinitionDraftStateResponse>> Draft(string code, CancellationToken ct)
        => Ok(await getDraft.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Saves the definition draft; the published definition does not change. Right
    /// <c>Registry.EditDefinition</c> (`BE-24`). Requires the <c>If-Match</c> header with the
    /// <c>definitionVersion</c> of the definition the form was built from: without it <c>422 ECR-REQ-0422</c>
    /// (<c>definitionVersionRequired</c>), another version — <c>409 ECR-REG-0409</c> (<c>definitionChanged</c>).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Full state of fields and rules, reason, draft version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{code}/definition/draft")]
    [ProducesResponseType<RegistryDefinitionDraftDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RegistryDefinitionDraftDto>> SaveDraft(
        string code, [FromBody] SaveRegistryDefinitionDraftRequest request, CancellationToken ct)
    {
        // L5-02: `If-Match` = `definitionVersion` of the definition the form was built from; read manually, as in `SaveDefinition`.
        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();
        return Ok(await saveDraft.HandleAsync(code, request, ct, ifMatch).ConfigureAwait(false));
    }

    /// <summary>
    /// Discards the definition draft without publishing. Right <c>Registry.EditDefinition</c> (`BE-24`).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="rowVersion">
    /// Draft version. In the query, not in the body: some clients and
    /// proxies drop a DELETE body, and the request carries nothing else.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{code}/definition/draft")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DiscardDraft(string code, [FromQuery] string? rowVersion, CancellationToken ct)
    {
        await discardDraft.HandleAsync(code, rowVersion, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Publishes the definition draft. Right <c>Registry.Publish</c> (`BE-24`).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Version of the draft being published.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/definition/publish")]
    [ProducesResponseType<RegistryDefinitionVersionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Publish(
        string code, [FromBody] PublishRegistryDefinitionRequest request, CancellationToken ct)
        => Ok(new RegistryDefinitionVersionResponse(
            await publish.HandleAsync(code, request, ct).ConfigureAwait(false)));

    /// <summary>
    /// History of registry definition changes. Right <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The history of the DEFINITION, not of entries: entry changes live in the cell log and
    /// in the validity windows themselves. The question this route answers is
    /// "why did this field appear here".
    /// </remarks>
    [HttpGet("{code}/history")]
    [ProducesResponseType<IReadOnlyList<RegistryHistoryEntryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<RegistryHistoryEntryDto>>> History(
        string code, CancellationToken ct)
        => Ok(await getHistory.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Where the registry is used. Right <c>Registry.EditDefinition</c> (`BE-24`).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ References to the REGISTRY itself, not to a single entry: columns of
    /// <c>Lookup</c> templates, fields of neighboring registries, substances of
    /// methodologies, entities of external sources. The response is needed BEFORE changing the
    /// definition — today a registry can be republished blindly.
    /// <para>
    /// ⚠ <c>total</c> and the length of <c>items</c> are different numbers: the list is truncated
    /// by the page, the counter is honest.
    /// </para>
    /// </remarks>
    [HttpGet("{code}/usage")]
    [ProducesResponseType<UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UsageResponse>> Usage(string code, CancellationToken ct)
        => Ok(await getUsage.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Where ONE registry entry is used: documents in whose cells or header it appears (FR-8.14).
    /// Right <c>Registry.EditDefinition</c>; documents — only of projects where the reader has <c>Document.View</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="entryId">Entry of this registry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// One row per document (kind <c>document</c>), the first <c>20</c>; <c>total</c> — all visible documents.
    /// Someone else's or a nonexistent entry — <c>404 ECR-REG-0404</c>, not "zero documents".
    /// </remarks>
    [HttpGet("{code}/entries/{entryId:long}/usage")]
    [ProducesResponseType<UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UsageResponse>> EntryUsage(string code, long entryId, CancellationToken ct)
        => Ok(await getEntryUsage.HandleAsync(code, entryId, ct).ConfigureAwait(false));

    /// <summary>Creates or updates an entry. Right <c>Registry.EditData</c>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="dto">Entry description.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// <c>Registry.EditData</c> and <c>Registry.EditDefinition</c> are different rights:
    /// changing values and changing the registry's field composition may be done by
    /// different users.
    /// </remarks>
    [HttpPost("{code}/entries")]
    // ⛔ The response type is declared EXPLICITLY, and the body is a named record, not an
    // anonymous object. Otherwise the OpenAPI schema keeps an empty 200,
    // there is nothing to generate the client type from, and the client describes the response with a
    // handwritten interface — with a mistake in a field name that nobody
    // will see (`A7-16`, `A7-32`).
    [ProducesResponseType<RegistryEntryIdResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<RegistryEntryIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Upsert(
        string code, [FromBody] RegistryEntryUpsertDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var isNew = dto.Id is null;
        // B167: losing to a concurrent identical request — retry in a fresh scope (RegistryWriteRetry), the response of the sequential retry.
        // ⚠ The lambda parameter is named like the handler: the EndpointCoverageTests guard (STATIC) sees a call of the same type.
        var result = await retry.RunAsync(upsert, upsert => upsert.HandleWithWarningsAsync(dto, code, ct)).ConfigureAwait(false);
        var id = result.Id;
        var body = new RegistryEntryIdResponse(id) { Warnings = result.Warnings };

        // 201 for a new entry, 200 for an update: the difference is visible to the client and
        // means whether a new Id appeared that will now sit in cells.
        // ⚠ One and the same NAMED record in both branches. Here stood an
        // anonymous `new { id }` for 201 — exactly what the comment above
        // warns against: the shape matched by chance, and the first rename of a
        // field would silently make 200 and 201 diverge.
        return isNew
            ? CreatedAtAction(nameof(Entries), new { code }, body)
            : Ok(body);
    }

    /// <summary>
    /// Import of registry entries from CSV. Right <c>Registry.EditData</c> (`BE-24`).
    /// </summary>
    /// <remarks>
    /// The report is always 200: row errors are data for the importer.
    /// At least one error or <c>dryRun</c> — nothing is written. The file ceiling is
    /// <c>Registries:ImportMaxBytes</c>. Columns are the field codes of the PUBLISHED
    /// definition plus <c>code</c>; value validation is the same as for manual
    /// editing of an entry (<see cref="UpsertRegistryEntryHandler"/>).
    /// </remarks>
    /// <param name="code">Registry code.</param>
    /// <param name="dryRun">Check only.</param>
    /// <param name="file">CSV in UTF-8 encoding.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/entries/import")]
    [ProducesResponseType<RegistryEntryImportReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ImportEntries(
        string code, [FromQuery] bool dryRun, IFormFile file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);

        var maxBytes = configuration.GetValue(
            "Registries:ImportMaxBytes", ImportRegistryEntriesHandler.DefaultMaxBytes);

        // Beyond the ceiling the file is not read — the handler will reject after the right check.
        var content = string.Empty;
        var notUtf8 = false;
        if (file.Length <= maxBytes)
        {
            // ⛔ L5-11: strict decoding. A file from Excel in cp1251 used to be read with the substitution character «�» and
            // Cyrillic was silently corrupted; now — 422 `entriesCsvNotUtf8` (after the right check in the handler).
            using var reader = new StreamReader(
                file.OpenReadStream(), new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true));
            try
            {
                content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            catch (System.Text.DecoderFallbackException)
            {
                notUtf8 = true;
            }
        }

        // B167: losing to a concurrent identical file — retry in a fresh scope (RegistryWriteRetry): the report of the sequential retry.
        // dryRun writes nothing and does not conflict, so the retry does not apply to it.
        return Ok(await retry
            .RunAsync(importEntries, importEntries => importEntries.HandleAsync(code, content, file.Length, maxBytes, dryRun, ct, notUtf8))
            .ConfigureAwait(false));
    }

    /// <summary>
    /// One registry entry in full: the name in all languages and field values.
    /// Right <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Entry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="accessDocumentId">
    /// The document in which the entry name is shown: the <c>Registry.View</c> right is also taken from the role on its project — then without field
    /// values. An invisible document is 404.
    /// </param>
    /// <remarks>
    /// ⛔ X-03/R-04: the entry edit form is opened from this response, not from the
    /// list row, where the name is in one language only and there are no field values.
    /// </remarks>
    [HttpGet("{code}/entries/{id:long}")]
    [ProducesResponseType<RegistryEntryDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryEntryDetailDto>> Entry(
        string code, long id, CancellationToken ct, [FromQuery] long? accessDocumentId = null)
        => Ok(await getEntry.HandleAsync(code, id, ct, accessDocumentId).ConfigureAwait(false));

    /// <summary>
    /// Changes the validity window of an entry. Right <c>Registry.EditData</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Entry.</param>
    /// <param name="request">New window.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// An entry is not deleted but closed by a date: a cell stores
    /// the <c>Id</c>, and deletion would make historical documents unreadable.
    /// </remarks>
    [HttpPost("{code}/entries/{id:long}/validity")]
    [ProducesResponseType<AffectedRowsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SetValidity(
        string code, long id, [FromBody] SetValidityRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var affected = await setValidity
            .HandleAsync(code, id, request.From, request.To, ct)
            .ConfigureAwait(false);

        // The number of affected rows is returned: whoever narrowed the window must
        // see the scale of the consequence, not just "ok".
        return Ok(new AffectedRowsResponse(affected));
    }

    /// <summary>
    /// Deletes a registry entry. Right <c>Registry.EditData</c> (FR-8.6).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Entry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ An entry referenced by data is not deleted — <c>409 ECR-REG-0409</c>
    /// with the number of references in <c>details.references</c>. In response the client
    /// offers to close the entry by a date (<c>POST …/validity</c>) rather than repeating
    /// the attempt: a retry would give the same refusal, because what must change is not the request but the intent.
    /// <para>
    /// ⚠ <c>code</c> in the path is checked by the handler: an entry of another registry —
    /// <c>404</c>, not a silent deletion "because the id matched".
    /// </para>
    /// </remarks>
    [HttpDelete("{code}/entries/{id:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteEntry(string code, long id, CancellationToken ct)
    {
        await deleteEntry.HandleAsync(code, id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Switches the master source of a registry <b>set</b>. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ An operation on a SET, and there is deliberately no "registry group" entity
    /// (<c>FR-13.10</c>): a group is the fact of one switch, not a property of a
    /// registry. The set is composed by whoever switches: they are the only one who knows which
    /// registries are linked <b>today</b>.
    ///
    /// ⚠ All or nothing: an unknown code in the list rejects the whole operation, and
    /// the "no open period" check is done once for the whole set.
    /// Half a block in one mode and half in another is worse than a refusal.
    /// </remarks>
    [HttpPut("source-kind")]
    [ProducesResponseType<AffectedRowsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SwitchSourceKind(
        [FromBody] SwitchSourceKindRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var changed = await switchSource
            .HandleAsync(request.RegistryCodes, request.SourceKind, request.Reason, ct)
            .ConfigureAwait(false);

        // ⚠ Returns how many REALLY changed, not the size of the set: the
        // set constantly contains registries that are already in the target mode,
        // and "switched 3" where one changed is untrue in the log.
        return Ok(new AffectedRowsResponse(changed));
    }
}

/// <summary>Request to switch the master source of a registry set.</summary>
/// <param name="RegistryCodes">Registry codes; an empty set is rejected.</param>
/// <param name="SourceKind">New source for all listed.</param>
/// <param name="Reason">
/// Reason. Mandatory: a year from now, the question "why was this set switched
/// together" is the only one that will have to be answered, and the answer must be in
/// the log, not in somebody's memory.
/// </param>
public sealed record SwitchSourceKindRequest(
    IReadOnlyList<string> RegistryCodes,
    Ecr.Domain.Enums.RegistrySourceKind SourceKind,
    string Reason);

/// <summary>Request to change the validity window of a registry entry.</summary>
/// <param name="From">Validity start; <c>null</c> means unbounded.</param>
/// <param name="To">Validity end; <c>null</c> means unbounded.</param>
public sealed record SetValidityRequest(DateOnly? From, DateOnly? To);

/// <summary>New registry definition version after saving.</summary>
/// <param name="DefinitionVersion">Definition version; grows with any change to the field and rule composition.</param>
public sealed record RegistryDefinitionVersionResponse(int DefinitionVersion);

/// <summary>Registry entry identifier.</summary>
/// <param name="Id">Entry.</param>
public sealed record RegistryEntryIdResponse(long Id)
{
    /// <summary>
    /// Violations of registry rules of levels <c>Info</c>/<c>Warning</c> (RT-17a, §7.1): the entry is saved, but
    /// the rule is not satisfied. Empty — no violations. Level <c>Error</c> does not get here — it
    /// rejects the entry (<c>422 ECR-REG-4221</c>).
    /// </summary>
    public IReadOnlyList<Ecr.Application.Registries.Rules.RegistryRuleViolationDto> Warnings { get; init; } = [];
}

/// <summary>How many rows the operation affected.</summary>
/// <param name="AffectedRows">Count.</param>
public sealed record AffectedRowsResponse(int AffectedRows);
