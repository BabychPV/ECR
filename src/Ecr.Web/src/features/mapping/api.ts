import { apiFetch, EcrApiError } from '@/api/client';
import type {
  CreateEntityFieldMapRequest,
  EntityFieldMapDto,
  MappedFieldPreview,
  MappingPreview,
} from '@/api/types';

/**
 * Default width of the view window, in days.
 *
 * ⚠ The same number as on the server. The duplication is deliberate and safe: the server
 * remains the source of truth (it will substitute its own if the bounds are not sent), and
 * here it is needed to show the person WHICH interval they are looking at.
 */
export const WindowDays = 7;

/** Bounds of the view window going back from the given moment. */
export function windowFrom(now: Date): { fromUtc: string; toUtc: string } {
  const from = new Date(now.getTime() - WindowDays * 24 * 60 * 60 * 1000);

  return { fromUtc: from.toISOString(), toUtc: now.toISOString() };
}

/**
 * Reads the mapping view.
 *
 * ⚠ The window bounds are passed EXPLICITLY although the server has its own defaults: without
 * them two consecutive requests would give different windows, and the person would see a number
 * "change by itself" between page refreshes.
 */
export function fetchMappingPreview(
  sourceEntityId: number,
  window: { fromUtc: string; toUtc: string },
): Promise<MappingPreview> {
  const query = new URLSearchParams({ fromUtc: window.fromUtc, toUtc: window.toUtc });

  return apiFetch<MappingPreview>(
    `/api/v1/sources/${sourceEntityId}/mapping/preview?${query.toString()}`,
  );
}

/**
 * Mappings that will put nothing into the document.
 *
 * ⛔ The function is pure and extracted from the view deliberately: this is the definition of a gap from
 * the mapping side, and it must be verified by a test, not by looking at the screen.
 * `RawOnly` is NOT included here — "points stay raw for reconciliation" is a deliberate
 * choice of the person (`D-118`), not a defect.
 */
export function brokenMaps(fields: readonly MappedFieldPreview[]): MappedFieldPreview[] {
  return fields.filter(
    (field) => field.outcome === 'NoData' || field.outcome === 'TargetMissing',
  );
}

/** Whether the view found no gaps at all. */
export function hasNoGaps(preview: MappingPreview): boolean {
  return (
    brokenMaps(preview.fields).length === 0 &&
    preview.unmappedSourceFields.length === 0 &&
    preview.uncoveredColumns.length === 0
  );
}

/**
 * Creates a mapping of a source field (Gap 1 of the parity directive with the old
 * system).
 *
 * ⛔ Before this function no screen had a way to create a mapping for
 * a just-added column or a source field just seen in the
 * gaps list — the only way left was manual SQL.
 */
export function createEntityFieldMap(body: CreateEntityFieldMapRequest): Promise<EntityFieldMapDto> {
  return apiFetch<EntityFieldMapDto>('/api/v1/entity-field-maps', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Pauses a mapping: collection under it no longer writes values (`BE-27`).
 *
 * ⛔ Not a deletion. The mapping remains together with units and row address — that is
 * why a pause is the way out for a mapping under which data has already been collected: it explains
 * that data, while deletion would leave it unexplained.
 */
export function pauseEntityFieldMap(fieldMapId: number): Promise<EntityFieldMapDto> {
  return apiFetch<EntityFieldMapDto>(`/api/v1/entity-field-maps/${fieldMapId}/pause`, {
    method: 'POST',
  });
}

/** Returns a paused mapping to collection (`BE-27`). */
export function resumeEntityFieldMap(fieldMapId: number): Promise<EntityFieldMapDto> {
  return apiFetch<EntityFieldMapDto>(`/api/v1/entity-field-maps/${fieldMapId}/resume`, {
    method: 'POST',
  });
}

/**
 * Accepts the unit that collection flagged instead of the declared one (`FR-16.9`).
 *
 * ⛔ A unit change in the source STOPS collection (`ECR-INT-0422`) and is not accepted
 * by code: a silent conversion gives plausible numbers whose error is found
 * at reconciliation a month later. This is a human decision, and the server writes it to the security
 * log together with both units.
 *
 * ⛔ The body is ALWAYS `{}`, without `sourceUnitId`: the server takes the unit from its own
 * flag (`EntityFieldMap.PendingSourceUnitId`), not from what the
 * client sends. The earlier signature accepted `sourceUnitId` as a parameter — the contract
 * (`AcceptSourceUnitChangeRequest.sourceUnitId: null | number`) leaves the field
 * for cancelling a manually declared unit, not for a mapping view
 * row: here the decision is always "accept what collection saw".
 */
export function acceptSourceUnitChange(fieldMapId: number): Promise<EntityFieldMapDto> {
  return apiFetch<EntityFieldMapDto>(`/api/v1/entity-field-maps/${fieldMapId}/accept-unit-change`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({}),
  });
}

/**
 * Deletes a mapping (`BE-27`).
 *
 * ⚠ The server refuses with `409 ECR-INT-0409` if data has already been collected under the mapping,
 * and puts `collectedPoints` in the refusal. The right response to it is a pause, not
 * a retry of the request; `isMappingInUse` distinguishes this case from the other refusals.
 */
export function deleteEntityFieldMap(fieldMapId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/entity-field-maps/${fieldMapId}`, { method: 'DELETE' });
}

/** Refusal code "mapping is not in that state" — the same as in `ErrorCodes.cs`. */
export const MappingStateConflictCode = 'ECR-INT-0409';

/** Catalogue key the server uses to mark exactly "data has already been collected under the mapping". */
export const MappingHasCollectedDataKey = 'err.ECR-INT-0409.mappingHasCollectedData';

/**
 * Catalogue key "the unit-change flag is already gone" (`FR-16.9`).
 *
 * ⛔ The same code `ECR-INT-0409` as "data has already been collected under the mapping" —
 * only the `messageKey` differs, so that is what is checked, not the code itself.
 */
const MappingUnitChangeNotPendingKey = 'err.ECR-INT-0409.mappingUnitChangeNotPending';

/** Refusal code "the unit that collection saw is not in the reference list" (`FR-16.9`). */
const PendingUnitNotInCatalogCode = 'ECR-INT-0422';

/** Catalogue key for the same refusal. */
const PendingUnitNotInCatalogKey = 'err.ECR-INT-0422.pendingUnitNotInCatalog';

/**
 * Whether this is the refusal "the unit-change flag is already gone" — someone else has decided
 * (accepted or paused) before this click.
 *
 * ⚠ On this refusal the view row closes the banner ITSELF, without a dialog: the person
 * has just seen a stale state, and the re-read list is the only thing worth
 * showing.
 */
export function isMappingUnitChangeNotPending(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === MappingStateConflictCode &&
    error.problem.extensions2?.['messageKey'] === MappingUnitChangeNotPendingKey
  );
}

/**
 * Whether this is the refusal "the unit that collection saw is not in the reference list" — the person
 * first has to create it at `/admin/units`.
 *
 * ⚠ The mapping stays paused and the accept buttons stay shown: the person
 * could have created the unit in another tab and come back to repeat the click.
 */
export function isPendingUnitNotInCatalog(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === PendingUnitNotInCatalogCode &&
    error.problem.extensions2?.['messageKey'] === PendingUnitNotInCatalogKey
  );
}

/**
 * How many points have already been collected, if the refusal is exactly about that; otherwise `null`.
 *
 * ⛔ `messageKey` is checked, not the code itself: `ECR-INT-0409` covers four
 * states (repeated pause, resuming a non-paused one, the same unit, collected
 * data), and offering a pause in reply to "already paused" is advice
 * to do what has already been done.
 *
 * ⚠ A NUMBER is returned, not `true`: the dialog must say "4,812 points
 * collected", otherwise the person chooses between pause and deletion blindly — the same
 * case as "N cells reference this record" in the reference list.
 */
export function collectedPointsBlockingDelete(error: unknown): number | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== MappingStateConflictCode) {
    return null;
  }

  const extensions = error.problem.extensions2 ?? {};

  if (extensions['messageKey'] !== MappingHasCollectedDataKey) {
    return null;
  }

  const points = extensions['collectedPoints'];

  return typeof points === 'number' ? points : null;
}
