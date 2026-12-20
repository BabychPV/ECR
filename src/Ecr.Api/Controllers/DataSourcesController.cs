using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// Data sources: connection configuration (<c>BE-21</c>, FR-14.3).
/// </summary>
/// <remarks>
/// ⚠ Not to be confused with <c>/api/v1/sources</c>: that holds collection ENTITIES inside a source
/// (AF elements and attributes, FLERT tables) and collection runs. Here — the
/// connections themselves, from which those entities are taken.
///
/// ⛔ There is no secret field in any request body or any response. A direct
/// human decision on <c>Q15-06</c>: sources run under the Windows authentication of
/// the service account, there is no secret store in the application. The response
/// keeps <c>hasSecret</c> — a sign that the environment nevertheless
/// supplies a secret for this source.
/// </remarks>
[ApiController]
[Route("api/v1/data-sources")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.DataSource)] // ✎ L-review #1300 MED-4: in the trash — neither changed nor run
public sealed class DataSourcesController(
    ListDataSourcesHandler list,
    SaveDataSourceHandler save,
    TestDataSourceConnectionHandler test,
    TestDataSourceFormHandler testForm,
    BrowseSourceCatalogHandler catalog,
    ProbeSourcePathHandler probe,
    Ecr.Application.Sources.ReclassifySourceEntitiesHandler reclassify,
    Ecr.Application.Sources.ResolveSourceElementIdsHandler elementIds) : ControllerBase
{
    /// <summary>
    /// Reclassification of the connection's existing collection entities into <c>D-597</c> kinds (DESIGN-PI-FLOW §1, AC-R).
    /// Permission <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Connection (<c>ext.DataSource</c>).</param>
    /// <param name="apply"><c>false</c> (default) — report only; <c>true</c> — write in one transaction with a log.</param>
    /// <param name="revert">
    /// <c>true</c> — the reverse move: every non-<c>Element</c> row returns to <c>Element</c> without an owner (reason
    /// <c>revert</c>); an occupied (<c>Element</c>, code) pair — <c>conflict</c>. Likewise a dry run until <c>apply</c>.
    /// </param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Touches only rows of kind <c>Element</c>; does not change already classified ones, does not create new rows. If the PI catalog was not
    /// read — <c>x|y</c> rows remain with the reason <c>catalogUnavailable</c>; an occupied target pair —
    /// <c>conflict</c>.
    /// </remarks>
    [HttpPost("{id:int}/entities/reclassify")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityReclassifyReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reclassify(
        int id, [FromQuery] bool? apply, [FromQuery] bool? revert, CancellationToken ct)
        => Ok(await reclassify.HandleAsync(id, apply ?? false, revert ?? false, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ all1217-pi-data-flow: reconciliation of the AF element IDs of the connection's collection entities (AF names are not unique — collection reads by ID).
    /// Permission <c>Integration.Manage</c>. Ambiguous names — state <c>Ambiguous</c> with candidates (ID + paths) to choose from.
    /// </summary>
    /// <param name="id">Connection.</param>
    /// <param name="apply"><c>false</c> (default) — report only; <c>true</c> — write with a log.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/entities/element-ids")]
    [ProducesResponseType<Ecr.Application.Sources.SourceElementIdReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolveElementIds(int id, [FromQuery] bool? apply, CancellationToken ct)
        => Ok(await elementIds.HandleAsync(id, apply ?? false, ct).ConfigureAwait(false));

    /// <summary>
    /// Source name catalog for mapping (FR-13.13). Permission <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// Without <c>path</c> — root elements; with a path — child elements and
    /// attributes of the element. The source did not respond within
    /// <c>Integration:CatalogTimeoutSeconds</c> or is down — <c>503 ECR-INT-0503</c>;
    /// authentication was denied — <c>502 ECR-INT-0502</c>.
    /// </remarks>
    [HttpGet("{id:int}/catalog")]
    [ProducesResponseType<SourceCatalogPage>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Catalog(
        int id,
        [FromQuery] string? path,
        [FromQuery] string? search,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct)
        => Ok(await catalog.HandleAsync(id, path, search, cursor, limit, ct).ConfigureAwait(false));

    /// <summary>
    /// "Check configuration" before the first collection (FR-13.17). Permission <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Reads ONE value with the same adapter that will later be used for collection, and
    /// stores nothing — unlike <c>POST …/collect</c>. A path that is not
    /// in the source catalog — <c>404 ECR-INT-0404</c> with a list of the closest
    /// names (<c>suggestions</c>, up to 5) among the catalog elements of the same
    /// level; the source did not respond within <c>Integration:CatalogTimeoutSeconds</c>
    /// or is down — <c>503 ECR-INT-0503</c>; authentication denied —
    /// <c>502 ECR-INT-0502</c>.
    /// </remarks>
    [HttpPost("{id:int}/probe")]
    [ProducesResponseType<SourcePathProbeResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Probe(int id, [FromBody] ProbeDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await probe.HandleAsync(id, request.Path, ct).ConfigureAwait(false));
    }

    /// <summary>List of sources. Permission <c>Integration.View</c> or <c>Integration.Manage</c>.</summary>
    /// <remarks>
    /// ⚠ Disabled sources are returned too: the screen from which a source is re-enabled
    /// would show an empty space instead of the reason without them.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<DataSourceView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Creates a source. Permission <c>Integration.Manage</c>.</summary>
    /// <remarks>
    /// Code taken, no name, address too long or carrying credentials —
    /// <c>422 ECR-REQ-0422</c> BEFORE the write.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<DataSourceView>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] SaveDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await save
            .CreateAsync(
                request.Code ?? string.Empty, request.NameL10n, request.Transport, request.Endpoint,
                request.SecondaryEndpoint, request.Catalog, request.MaxParallel, request.SecretConfirmation?.Reveal(),
                Credentials(request), ct)
            .ConfigureAwait(false);

        return Created(new Uri("/api/v1/data-sources", UriKind.Relative), created);
    }

    /// <summary>Changes a source. Permission <c>Integration.Manage</c>.</summary>
    /// <remarks>
    /// ⚠ The code does not change: collection entities rely on it, and
    /// renaming the key would look like a label edit but would be a move of
    /// the whole collection configuration.
    ///
    /// ⛔ A new address (transport, primary or secondary address — the rule is in
    /// <c>DataSourceAddress</c>) of a source for which the environment supplies a secret, without
    /// a correct <c>secretConfirmation</c> — <c>422
    /// err.ECR-REQ-0422.dataSourceSecretReentryRequired</c> BEFORE the write (S3). The
    /// security log gets the old and the new address; the secret — never.
    /// </remarks>
    [HttpPut("{id:int}")]
    [ProducesResponseType<DataSourceView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(
        int id, [FromBody] SaveDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ `If-Match` with `rowVersion` is mandatory: missing — 422, someone else's version —
        // 409 ECR-JOB-0409. Read from the request, not `[FromHeader]` — the same
        // reason as in `CollectionSchedulesController`.
        var ifMatch = Request.Headers[HeaderNames.IfMatch].ToString();

        return Ok(await save
            .UpdateAsync(
                id, request.NameL10n, request.Transport, request.Endpoint, request.SecondaryEndpoint,
                request.Catalog, request.MaxParallel, request.IsActive, ifMatch, request.SecretConfirmation?.Reveal(),
                request.ConfirmEndpointChange, Credentials(request), ct)
            .ConfigureAwait(false));
    }

    /// <summary>Credentials from the body: missing fields — "do not change" (R-08).</summary>
    private static SourceCredentialsInput Credentials(SaveDataSourceRequest request)
        => new(request.AuthMode, request.UserName, request.Password, request.ClearPassword);

    /// <summary>
    /// Checks the connection to the source. Permission <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>200</c>, not <c>202</c>: the probe reads ONE level of the source catalog
    /// and fits into the response — unlike collection, which goes over a range
    /// and therefore returns a <c>jobId</c>.
    ///
    /// ⚠ The check goes to the security log (without a reason — source-test-hang); a source refusal is
    /// <c>{ ok: false, error, messageKey }</c>, not a request error. A probe of this same
    /// source that is already running — <c>409 ECR-JOB-0409</c>. The check deadline is
    /// <c>Sources:TestTimeoutSeconds</c> (default 90 s): after it <c>{ ok: false, error: timeout,
    /// messageKey: integration.test.timeout, timeoutSeconds }</c>, even if the source driver still hangs.
    ///
    /// ⛔ <c>error</c> — only a category (<c>auth</c>, <c>unreachable</c>,
    /// <c>tls</c>, <c>timeout</c>, <c>notConfigured</c>, <c>query</c>, <c>other</c>,
    /// <c>adapterNotRegistered</c>), <c>messageKey</c> — <c>integration.test.failed.{category}</c>.
    /// The raw exception text — only in the server log (S3: otherwise the button is a network scanner).
    /// A source without a catalog query (FLERT, gas composition) is checked by the connection itself:
    /// <c>{ ok: true, entities: 0, messageKey: integration.test.connectedNoCatalog }</c>.
    /// </remarks>
    [HttpPost("{id:int}/test")]
    [ProducesResponseType<DataSourceTestResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Test(
        int id, [FromBody] TestDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await test.HandleAsync(id, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Checks the connection from UNSAVED form values (P-1126-SRCCRED §13.1). Permission <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Stores nothing. Only <c>PiSqlClient</c> and <c>Sql</c> (otherwise <c>422 dataSourceTestTransport</c>); the same
    /// address validation as on save. The password comes from the body; the stored one is substituted only by <c>sourceId</c> with the same
    /// target and login, otherwise <c>422 dataSourcePasswordReentryRequired</c>. No more than 5 per minute per user
    /// (<c>429 tooManySourceTests</c>); after 3 consecutive login denials the target is paused for 15 min (<c>429 sourceTestTargetPaused</c>).
    /// The response is as in <c>POST …/{id}/test</c>: category only; the security log has no address or password.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "SourceId")]
    [HttpPost("test-connection")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Ecr.Api.Security.SourceTestRateLimitPolicy.PolicyName)]
    [ProducesResponseType<DataSourceTestResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> TestConnection(
        [FromBody] TestDataSourceConnectionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await testForm.HandleAsync(
            new DataSourceFormTest(
                request.SourceId, request.Transport, request.Endpoint, request.SecondaryEndpoint, request.Catalog,
                request.AuthMode, request.UserName, request.Password),
            ct).ConfigureAwait(false));
    }
}

/// <summary>Body for creating and changing a source.</summary>
/// <remarks>
/// ⛔ There is deliberately no "set secret" field here (<c>Q15-06</c>).
/// <c>SecretConfirmation</c> is different: proof of knowing the secret set in
/// the environment, when it would go to a new address (S3). It is only compared.
/// </remarks>
/// <param name="Code">Source code; ignored on change.</param>
/// <param name="NameL10n">Name in the catalog languages; at least one language.</param>
/// <param name="Transport">Transport: <c>PiWebApi</c>, <c>PiSqlClient</c>, <c>Sql</c>.</param>
/// <param name="Endpoint">Address or connection string — without credentials.</param>
/// <param name="SecondaryEndpoint">Secondary address; <c>null</c> — none.</param>
/// <param name="Catalog">Source catalog or database.</param>
/// <param name="MaxParallel">Ceiling on parallel calls; <c>null</c> — default.</param>
/// <param name="IsActive">Whether to collect from the source; ignored on create.</param>
/// <param name="SecretConfirmation">
/// Re-entered source secret. Mandatory only when the environment
/// has a secret for this source and the address is new (create or change of
/// transport, primary or secondary address); otherwise ignored. Not
/// stored and not returned.
/// </param>
/// <param name="ConfirmEndpointChange">
/// Explicit confirmation of a source address change for Windows authentication (no secret
/// or it is <c>Negotiate</c>): without it — <c>422
/// err.ECR-REQ-0422.dataSourceEndpointChangeUnconfirmed</c>. For sources with a
/// secret it is ignored; not needed on create.
/// </param>
/// <param name="AuthMode">
/// How the source signs in (P-1126-SRCCRED): <c>Windows</c> — the ECR service account, <c>UserPassword</c> —
/// the login and password below (only <c>PiSqlClient</c> and <c>Sql</c>). <c>null</c> — do not change (a client that does not know the field).
/// </param>
/// <param name="UserName">Source login, 1..256 characters; <c>null</c> — do not change.</param>
/// <param name="Password">
/// ⛔ Write-only: the source password. <c>null</c> or empty — do not change. Encrypted before writing and NEVER returned
/// — the response has only <c>hasPassword</c>.
/// </param>
/// <param name="ClearPassword">Erase the stored password (like <c>clearPassword</c> in SMTP).</param>
public sealed record SaveDataSourceRequest(
    string? Code,
    IReadOnlyDictionary<string, string>? NameL10n,
    ExternalTransport Transport,
    string? Endpoint,
    string? SecondaryEndpoint = null,
    string? Catalog = null,
    int? MaxParallel = null,
    bool IsActive = true,
    SecretString? SecretConfirmation = null,
    bool ConfirmEndpointChange = false,
    SourceAuthMode? AuthMode = null,
    string? UserName = null,
    SecretString? Password = null,
    bool ClearPassword = false);

/// <summary>Connection check body.</summary>
/// <param name="Reason">
/// ⚠ Deprecated (source-test-hang, 2026-12-09): the reason is no longer entered and not written to the security log. The field
/// stays optional so that an old client does not get a 400; the value is ignored. Will be removed from the contract.
/// </param>
public sealed record TestDataSourceRequest(string? Reason = null);

/// <summary>Mapping configuration probe body (FR-13.17).</summary>
/// <param name="Path">Mapping path in the source, 1 to 500 characters.</param>
public sealed record ProbeDataSourceRequest(string? Path);

/// <summary>
/// Body for checking the connection from UNSAVED form values (<c>POST /api/v1/data-sources/test-connection</c>,
/// P-1126-SRCCRED §13.1). Stores nothing.
/// </summary>
/// <param name="SourceId">
/// The source whose stored password may be substituted — only when the target (transport, addresses, login) has not changed;
/// <c>null</c> — a new connection.
/// </param>
/// <param name="Transport">Transport: only <c>PiSqlClient</c> and <c>Sql</c> are checked from the body.</param>
/// <param name="Endpoint">Connection string — without credentials (the same validation as on save).</param>
/// <param name="SecondaryEndpoint">Secondary address; <c>null</c> — none.</param>
/// <param name="Catalog">Source catalog or database.</param>
/// <param name="AuthMode">How to sign in: <c>Windows</c> or <c>UserPassword</c>.</param>
/// <param name="UserName">Login for <c>UserPassword</c>.</param>
/// <param name="Password">⛔ Write-only: the password from the form; not stored, not returned, not written to the log.</param>
/// <param name="Reason">⚠ Deprecated (source-test-hang): optional and ignored — see <see cref="TestDataSourceRequest"/>.</param>
public sealed record TestDataSourceConnectionRequest(
    int? SourceId,
    ExternalTransport Transport,
    string? Endpoint,
    string? SecondaryEndpoint = null,
    string? Catalog = null,
    SourceAuthMode AuthMode = SourceAuthMode.Windows,
    string? UserName = null,
    SecretString? Password = null,
    string? Reason = null);
