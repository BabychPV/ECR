using Ecr.Api.Security;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// Report datasets: stable views <c>rpt.ds_&lt;Code&gt;</c> for external reports (SSRS), built from template tables with
/// column mapping and period boundaries. The definition is edited as a draft, publishing regenerates the view.
/// </summary>
[ApiController]
[Route("api/v1/report-datasets")]
[Authorize]
public sealed class ReportDatasetsController(
    ReportDatasetQueries queries,
    SaveReportDatasetHandler save,
    PublishReportDatasetHandler publish,
    PreviewReportDatasetHandler preview,
    ReportDatasetLifecycleHandler lifecycle,
    ReportDatasetColumnChainHandler chain) : ControllerBase
{
    /// <summary>List of datasets. Archived (retired) ones — only with <paramref name="includeArchived"/>.</summary>
    /// <param name="templateCode">Only datasets that read this template.</param>
    /// <param name="includeArchived">Show archived datasets too.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ReportDatasetListItem>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetListItem>>> List(
        [FromQuery] string? templateCode, [FromQuery] bool includeArchived, CancellationToken ct)
        => Ok(await queries.ListAsync(templateCode, includeArchived, ct).ConfigureAwait(false));

    /// <summary>
    /// Deletes a dataset that was never published, together with its draft. A published dataset is not deleted (409): it
    /// is archived. Right <c>ReportDataset.Edit</c>; the action is in the publication log.
    /// </summary>
    /// <param name="id">Dataset.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await lifecycle.DeleteAsync(id, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Archives a published dataset: the <c>rpt.ds_&lt;Code&gt;</c> view is removed, revisions and the log stay. If the view
    /// is read by another database object — 409 with a list of dependents, nothing changes. Right <c>ReportDataset.Edit</c>.
    /// </summary>
    /// <param name="id">Dataset.</param>
    /// <param name="request">Reason (goes to the publication log).</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/archive")]
    [ProducesResponseType<ReportDatasetArchivedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetArchivedDto>> Archive(
        int id, [FromBody] ArchiveReportDatasetRequest request, CancellationToken ct)
        => Ok(await lifecycle.ArchiveAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Creates a dataset with a first draft. The body is the definition; the exchange file <c>ecr-report-dataset.json</c> has the same shape.</summary>
    [HttpPost]
    [ProducesResponseType<ReportDatasetSavedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetSavedDto>> Create([FromBody] ReportDatasetSpec spec, CancellationToken ct)
        => Ok(await save.CreateAsync(spec, ct).ConfigureAwait(false));

    /// <summary>Definition for the editor: the draft, or without it the active revision.</summary>
    [HttpGet("{id:int}/draft")]
    [ProducesResponseType<ReportDatasetEditorDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReportDatasetEditorDto>> GetDraft(int id, CancellationToken ct)
        => Ok(await queries.GetEditorAsync(id, ct).ConfigureAwait(false));

    /// <summary>Saves the whole draft.</summary>
    [HttpPut("{id:int}/draft")]
    [ProducesResponseType<ReportDatasetSavedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetSavedDto>> SaveDraft(
        int id, [FromBody] SaveReportDatasetDraftRequest request, CancellationToken ct)
        => Ok(await save.SaveDraftAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Checks the submitted definition against the publishing rules, saving nothing.</summary>
    [HttpPost("{id:int}/draft/validate")]
    [ProducesResponseType<ReportDatasetCheckDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReportDatasetCheckDto>> Validate(int id, [FromBody] ReportDatasetSpec spec, CancellationToken ct)
        => Ok(await queries.CheckAsync(id, spec, ct).ConfigureAwait(false));

    /// <summary>Publishes the draft and regenerates the dataset view.</summary>
    [HttpPost("{id:int}/draft/publish")]
    [ProducesResponseType<ReportDatasetPublishedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetPublishedDto>> Publish(
        int id, [FromBody] PublishReportDatasetRequest request, CancellationToken ct)
        => Ok(await publish.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// First data rows of a dataset for one project. A separate right <c>ReportDataset.PreviewData</c>; each call is in the
    /// security log.
    /// </summary>
    [HttpPost("{id:int}/draft/preview")]
    [ProducesResponseType<DatasetPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetPreview>> Preview(
        int id, [FromBody] PreviewReportDatasetRequest request, CancellationToken ct)
        => Ok(await preview.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>History of revisions.</summary>
    [HttpGet("{id:int}/revisions")]
    [ProducesResponseType<IReadOnlyList<ReportDatasetRevisionInfo>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetRevisionInfo>>> Revisions(int id, CancellationToken ct)
        => Ok(await queries.ListRevisionsAsync(id, ct).ConfigureAwait(false));

    /// <summary>Dataset definition file (<c>ecr-report-dataset.json</c>): the draft, or without it the active revision.</summary>
    [HttpGet("{id:int}/export")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Export(int id, CancellationToken ct)
    {
        var file = await queries.ExportAsync(id, ct).ConfigureAwait(false);
        Response.Headers.ContentDisposition =
            ExportAttachment.Header(file.FileBaseName, "report-dataset", ReportDatasetQueries.FileExtension);
        return File(file.Content, "application/json");
    }

    /// <summary>
    /// PI-FLOW-B (<c>D-600</c>): "Show chain" for a dataset column — per source: template table column → the methodology
    /// that writes it, → the fields the script reads, → the collection entity → the data source. By the draft, or without it by the active
    /// revision. Metadata only; right <c>ReportDataset.View</c>.
    /// </summary>
    /// <param name="id">Dataset.</param>
    /// <param name="column">Dataset column code.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/column-chain")]
    [ProducesResponseType<ReportDatasetColumnChainDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReportDatasetColumnChainDto>> ColumnChain(int id, [FromQuery] string? column, CancellationToken ct)
        => Ok(await chain.HandleAsync(id, column, ct).ConfigureAwait(false));

    /// <summary>Coverage of active revisions when a template changes; with <paramref name="templateVersionId"/> — in advance for a version.</summary>
    /// <param name="datasetId">One dataset; without it — all current ones.</param>
    /// <param name="templateVersionId">Candidate template version.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("coverage")]
    [ProducesResponseType<IReadOnlyList<ReportDatasetCoverageItemDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetCoverageItemDto>>> Coverage(
        [FromQuery] int? datasetId, [FromQuery] int? templateVersionId, CancellationToken ct)
        => Ok(await queries.CoverageAsync(datasetId, templateVersionId, ct).ConfigureAwait(false));

    /// <summary>Rows with data outside the source boundary of the active revision: counts by month. Reads data — on demand.</summary>
    /// <param name="id">Dataset.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/out-of-range-rows")]
    [ProducesResponseType<IReadOnlyList<DatasetOutOfRangeRows>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<DatasetOutOfRangeRows>>> OutOfRangeRows(int id, CancellationToken ct)
        => Ok(await queries.OutOfRangeRowsAsync(id, ct).ConfigureAwait(false));

    /// <summary>Result of the last nightly "rows outside the boundary" check. Does not read data.</summary>
    /// <param name="id">Dataset.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/range-check")]
    [ProducesResponseType<DatasetRangeCheck>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DatasetRangeCheck>> RangeCheck(int id, CancellationToken ct)
        => Ok(await queries.LastRangeCheckAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Consequences of publishing a template version for report datasets — for the version publishing dialog. Right
    /// <c>Template.Publish</c>.
    /// </summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("template-version-impact/{templateVersionId:int}")]
    [ProducesResponseType<IReadOnlyList<ReportDatasetCoverageItemDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetCoverageItemDto>>> TemplateVersionImpact(int templateVersionId, CancellationToken ct)
        => Ok(await queries.TemplateVersionImpactAsync(templateVersionId, ct).ConfigureAwait(false));

    /// <summary>Auto-mapping of a new source: a source column suggestion for each dataset column.</summary>
    /// <param name="request">Dataset columns and the source table.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("source-columns/automap")]
    [ProducesResponseType<ReportDatasetAutoMapDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReportDatasetAutoMapDto>> AutoMap([FromBody] ReportDatasetAutoMapRequest request, CancellationToken ct)
        => Ok(await queries.AutoMapAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Columns of the join view: a permit header or table, a registry; without <paramref name="kind"/> — the header of the document of template
    /// <paramref name="code"/>. Metadata only.
    /// </summary>
    /// <param name="kind">Join kind.</param>
    /// <param name="code">Code of the permit type, registry or template.</param>
    /// <param name="table">Code of the permit type table.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("join-columns")]
    [ProducesResponseType<DatasetSourceSchema>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetSourceSchema>> JoinColumns(
        [FromQuery] ReportDatasetJoinKind? kind, [FromQuery] string? code, [FromQuery] string? table, CancellationToken ct)
        => Ok(await queries.DescribeJoinAsync(kind, code, table, ct).ConfigureAwait(false));

    /// <summary>
    /// Multiplicity of the join of a saved draft: source rows, unpaired, multiplied. Reads data — on demand. Right
    /// <c>ReportDataset.Edit</c>.
    /// </summary>
    /// <param name="id">Dataset.</param>
    /// <param name="request">Source and join alias.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/draft/check-join")]
    // ⛔ S-9 (audit 17.12): a heavy query without a rate limit — the same limit as in search (30 per 10 s per user).
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)]
    [ProducesResponseType<DatasetJoinCardinality>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetJoinCardinality>> CheckJoin(
        int id, [FromBody] CheckReportDatasetJoinRequest request, CancellationToken ct)
        => Ok(await queries.CheckJoinAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Columns of the stable view of a template table — for choosing a source in the editor; for the <c>CalcSubject</c> form — columns
    /// of the calculation stream view <c>rpt.cs_&lt;Code&gt;</c> (<paramref name="calcSubjectCode"/>, table codes not needed). Metadata only.
    /// </summary>
    [HttpGet("source-columns")]
    [ProducesResponseType<DatasetSourceSchema>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetSourceSchema>> SourceColumns(
        [FromQuery] string? templateCode,
        [FromQuery] string? sheetCode,
        [FromQuery] string? tableCode,
        [FromQuery] ReportDatasetSourceShape shape,
        [FromQuery] string? calcSubjectCode,
        CancellationToken ct)
        => Ok(await queries.DescribeSourceAsync(templateCode, sheetCode, tableCode, shape, ct, calcSubjectCode).ConfigureAwait(false));

    /// <summary>
    /// Calculation streams for the "External calculation" source (integ-calc-pi-3): code, name, whether active, permit type,
    /// methodology. Metadata only; right <c>ReportDataset.View</c>.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("calc-subjects")]
    [ProducesResponseType<IReadOnlyList<DatasetCalcSubject>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<DatasetCalcSubject>>> CalcSubjects(CancellationToken ct)
        => Ok(await queries.ListCalcSubjectsAsync(ct).ConfigureAwait(false));
}
