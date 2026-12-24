import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type {
  BindingPageDto,
  BindingState,
  BindingSummaryDto,
  CalculationBindingDto,
  CalculationLevel,
  CalculationResultDto,
  CreateMethodologyRequest,
  CreateMethodologyVersionRequest,
  MethodologyDraftVersionDto,
  MethodologyPublicationDiff,
  MethodologyRequiredInputDto,
  DerivedRequiredInputsDto,
  MethodologySummaryDto,
  MethodologyTestCaseDto,
  MethodologyNameDto,
  MethodologyTraceStepsDto,
  PublishMethodologyRequest,
  RenameMethodologyRequest,
  SaveCalculationBindingRequest,
  SaveMethodologyRequiredInputRequest,
  SaveMethodologyTestCaseRequest,
  SetMethodologyModesRequest,
  SetTraceStepsRequest,
} from '@/api/types';

/*
 * ⛔ The address in EACH function is written out in full, not assembled from a helper.
 * This is not verbosity: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * looks in the client code for exactly the `/api/v1/…` literals together with the method next to them.
 * A prefix moved into a helper would make half of the server actions "unreachable from
 * the interface", i.e. the guard would start demanding buttons that already exist.
 */

/**
 * Calls of the methodology configurator (`FR-9.15`).
 *
 * ⛔ Reading here is **not the same** as `GET /api/v1/methodologies`. That list
 * returns only published versions, the ones used for calculation. The configurator asks about
 * what is being edited, and only a draft can be edited, so it needs the draft
 * too. An attempt to make do with a single list would end with the "Publish" button
 * standing for versions that, by construction, are not in the list.
 */

/** All versions of a methodology, including drafts. */
export function methodologyVersions(
  methodologyId: number,
): Promise<MethodologyDraftVersionDto[]> {
  return apiFetch<MethodologyDraftVersionDto[]>(
    `/api/v1/methodologies/${String(methodologyId)}/versions`,
  );
}

/**
 * Creates a draft version: a clone of an existing one or an empty one.
 *
 * ⛔ A clone is **the only way to change a published version** (`FR-9.1`): it is
 * immutable, because already submitted forms refer to its numbers.
 */
export function createMethodologyVersion(
  methodologyId: number,
  body: {
    readonly versionNumber: string;
    readonly copyFromVersionId: number | null;
    readonly level: CalculationLevel;
    /** ⛔ Explicitly and script only (✎ 24.11: the formula engine was removed from the interface). */
    readonly engine: 'Script';
  },
): Promise<MethodologyDraftVersionDto> {
  return apiFetch<MethodologyDraftVersionDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        versionNumber: body.versionNumber,
        copyFromVersionId: body.copyFromVersionId,
        level: body.level,
        engine: body.engine,
      } satisfies CreateMethodologyVersionRequest),
    },
  );
}

/**
 * Publishes a draft version. The `Calculation.Publish` permission is **dangerous**
 * (`sec.Permission.IsDangerous`), and is not granted to built-in roles by the seed
 * (`PublishMethodologyHandler`).
 *
 * ⛔ The reason for the change and the effective date are mandatory on the server
 * (`ECR-CALC-0422`, FR-14.7): without a date it is unclear which periods to calculate with this
 * version and which with the previous one.
 */
export function publishMethodologyVersion(
  methodologyId: number,
  versionId: number,
  body: PublishMethodologyRequest,
): Promise<MethodologyPublicationDiff> {
  return apiFetch<MethodologyPublicationDiff>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/publish`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    },
  );
}

/**
 * Creates a container methodology, **without any version**.
 *
 * ⛔ The first version is created by a separate action, and this is not a redundant step: it has its own
 * expressiveness ladder level and its own calculation modes, so merging both actions
 * would mean making these decisions for the methodologist at a moment when they have not even
 * named the methodology yet.
 */
export function createMethodology(body: CreateMethodologyRequest): Promise<MethodologySummaryDto> {
  return apiFetch<MethodologySummaryDto>('/api/v1/methodologies', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Required input columns of a version (directive "required input columns
 * of a methodology", gate before saving a cell).
 */
export function methodologyRequiredInputs(
  methodologyId: number,
  versionId: number,
): Promise<MethodologyRequiredInputDto[]> {
  return apiFetch<MethodologyRequiredInputDto[]>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/required-inputs`,
  );
}

/**
 * ✎ D-578: derived required inputs of a version: fields the script reads (read-only), with the methodologist's exception
 * (Block/Warn/Optional) from the `required-inputs` list. `status` ≠ `available` means there is no automatic list.
 */
export function methodologyDerivedInputs(
  methodologyId: number,
  versionId: number,
): Promise<DerivedRequiredInputsDto> {
  return apiFetch<DerivedRequiredInputsDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/derived-inputs`,
  );
}

/**
 * Creates or changes a required input column.
 *
 * ⚠ The key is `ColumnDefId`, not a code: unlike rules and outputs, this
 * requirement has no natural code, and uniqueness is held by the pair
 * (version, column).
 */
export function saveMethodologyRequiredInput(
  methodologyId: number,
  versionId: number,
  columnDefId: number,
  body: SaveMethodologyRequiredInputRequest,
): Promise<MethodologyRequiredInputDto> {
  return apiFetch<MethodologyRequiredInputDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/required-inputs/${String(columnDefId)}`,
    { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
  );
}

/** Removes a required input column of a draft (✎ P-1124-1: "list/edit/remove"). */
export function deleteMethodologyRequiredInput(
  methodologyId: number,
  versionId: number,
  columnDefId: number,
): Promise<void> {
  return apiFetch<void>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/required-inputs/${String(columnDefId)}`,
    { method: 'DELETE' },
  );
}

/** Golden set of a version (`FR-13.7`). */
export function methodologyTestCases(
  methodologyId: number,
  versionId: number,
): Promise<MethodologyTestCaseDto[]> {
  return apiFetch<MethodologyTestCaseDto[]>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/tests`,
  );
}

/**
 * Records a golden set test.
 *
 * ⛔ Not "tests for the sake of tests" but a publication condition (`FR-9.12`): an empty set is
 * NOT green, and a version without it is not published at all.
 */
export function saveMethodologyTestCase(
  methodologyId: number,
  versionId: number,
  code: string,
  body: SaveMethodologyTestCaseRequest,
): Promise<MethodologyTestCaseDto> {
  return apiFetch<MethodologyTestCaseDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/tests/${encodeURIComponent(code)}`,
    { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
  );
}

/**
 * Sets the calculation modes of a draft.
 *
 * ⛔ The first two modes silently change **all** the numbers of a version without changing a single
 * formula (`FR-9.9`, `FR-16.11`). That is why this is a separate action rather than a field when creating
 * a version, and why both are mandatory in the publication diff (`D-78`).
 */
export function saveMethodologyModes(
  methodologyId: number,
  versionId: number,
  body: SetMethodologyModesRequest,
): Promise<MethodologyDraftVersionDto> {
  return apiFetch<MethodologyDraftVersionDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/modes`,
    { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
  );
}

/**
 * Methodology flag "trace intermediate steps" (`D-565`, PERF-03).
 *
 * ⚠ Lives on the METHODOLOGY, not on the version: it does not change numbers, so it is switched on without a draft or publication.
 */
export function methodologyTraceSteps(methodologyId: number): Promise<MethodologyTraceStepsDto> {
  return apiFetch<MethodologyTraceStepsDto>(`/api/v1/methodologies/${String(methodologyId)}/trace-steps`);
}

/** Turns recording of a methodology's intermediate steps on or off (`D-565`). */
export function saveMethodologyTraceSteps(
  methodologyId: number,
  body: SetTraceStepsRequest,
): Promise<MethodologyTraceStepsDto> {
  return apiFetch<MethodologyTraceStepsDto>(
    `/api/v1/methodologies/${String(methodologyId)}/trace-steps`,
    { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
  );
}

/**
 * Renames a methodology (ms-rename): one name per interface language; if empty, the code becomes the name.
 * Permission `Calculation.EditFormula`; the code does not change.
 */
export function renameMethodology(methodologyId: number, body: RenameMethodologyRequest): Promise<MethodologyNameDto> {
  return apiFetch<MethodologyNameDto>(
    `/api/v1/methodologies/${String(methodologyId)}/name`,
    { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
  );
}

/** Bindings in short: what the program connected by itself in numbers, exceptions and problems as lines. */
export function bindingSummary(methodologyId: number): Promise<BindingSummaryDto> {
  return apiFetch<BindingSummaryDto>(`/api/v1/methodologies/${String(methodologyId)}/bindings/summary`);
}

/** Rows of one page of the full list. */
const BindingPageSize = 100;

/** What the full list is narrowed to. */
export interface BindingFilter {
  readonly search: string;
  readonly state: BindingState | null;
  readonly templateVersionId: number | null;
}

/**
 * Bindings of a methodology to document columns, one page; the search is made by the server over all of them.
 *
 * ⚠ A binding lives on the METHODOLOGY, not on its version: it outlives all versions
 * at once and is not copied by cloning. So there is no version in the address.
 */
export function calculationBindings(methodologyId: number, filter: BindingFilter, cursor: string | null): Promise<BindingPageDto> {
  const query = new URLSearchParams({ limit: String(BindingPageSize) });
  if (filter.search !== '') query.set('search', filter.search);
  if (filter.state !== null) query.set('state', filter.state);
  if (filter.templateVersionId !== null) query.set('templateVersionId', String(filter.templateVersionId));
  if (cursor !== null) query.set('cursor', cursor);

  return apiFetch<BindingPageDto>(`/api/v1/methodologies/${String(methodologyId)}/bindings/page?${query.toString()}`);
}

/**
 * Binds a methodology output to a document column.
 *
 * ⛔ Without a binding, a document recalculation completes successfully and calculates
 * nothing: the scheduler takes methodologies precisely from `cfg.CalculationBinding`, and
 * an empty set of bindings is not an error.
 *
 * ⚠ The table is NOT passed in the request: it is derived from the column. Two fields about
 * the same thing diverge silently, and a binding with a foreign table simply
 * does not fire.
 */
export function saveCalculationBinding(
  methodologyId: number,
  columnDefId: number,
  outputCode: string,
  body: SaveCalculationBindingRequest,
): Promise<CalculationBindingDto> {
  return apiFetch<CalculationBindingDto>(
    `/api/v1/methodologies/${String(methodologyId)}/bindings/${String(columnDefId)}/${encodeURIComponent(outputCode)}`,
    { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
  );
}

/**
 * Numbers produced by the current calculation run on a document.
 *
 * ⛔ A separate read, not a field of the table slice, and this is `D-69`: a methodology result
 * does not end up in `doc.CellValue`; it reaches the document by reference through
 * `cfg.CalculationBinding`. Until then there was nowhere at all to see this number.
 */
export function calculationResults(
  documentId: number,
  periodKey: number,
): Promise<CalculationResultDto[]> {
  return apiFetch<CalculationResultDto[]>(
    `/api/v1/documents/${String(documentId)}/calculation-results?periodKey=${String(periodKey)}`,
  );
}

/** Codes of the registries changed after the calculation - for a month without numbers (template formulas only). */
export function changedRegistriesWithoutNumbers(documentId: number, periodKey: number): Promise<string[]> {
  return apiFetch<string[]>(
    `/api/v1/documents/${String(documentId)}/calculation-results/changed-registries?periodKey=${String(periodKey)}`,
  );
}

/** Coverage of a version (`BE-25`): output → columns, and columns waiting for an output the version does not declare. */
export type MethodologyCoverageDto = components['schemas']['MethodologyCoverageDto'];

/** Difference between two versions (`BE-25`): formulas, constants, tests. */
export type MethodologyVersionDiffDto = components['schemas']['MethodologyVersionDiffDto'];

/** Coverage matrix of a version. Disabled bindings are counted by the server neither as coverage nor as expectation. */
export function methodologyCoverage(
  methodologyId: number,
  versionId: number,
): Promise<MethodologyCoverageDto> {
  return apiFetch<MethodologyCoverageDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/coverage`,
  );
}

/** What changed in version `versionId` compared with `baseVersionId` of the same methodology. */
export function methodologyVersionDiff(
  methodologyId: number,
  versionId: number,
  baseVersionId: number,
): Promise<MethodologyVersionDiffDto> {
  return apiFetch<MethodologyVersionDiffDto>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}/diff?baseVersionId=${String(baseVersionId)}`,
  );
}

/**
 * Deletes a draft version.
 *
 * ⚠ Published, deprecated or already used in a calculation: `409`
 * `ECR-CALC-0409`, the reason is in `reason` (`Published`, `Deprecated`, `UsedInCalculations`).
 */
export function deleteMethodologyVersion(methodologyId: number, versionId: number): Promise<void> {
  return apiFetch<void>(
    `/api/v1/methodologies/${String(methodologyId)}/versions/${String(versionId)}`,
    { method: 'DELETE' },
  );
}
