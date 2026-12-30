import type { TableSliceDto } from '@/api/types';
import { byVersion, type PendingEdit } from './cellPatchRequest';
import { withKnownVersions } from './knownVersions';
import { currentDocumentId } from './pendingStore';

/*
 * PSS-17: the entry both slice savers use. A batch within the server ceiling - every ordinary save - is one request and needs
 * nothing else; the split, its progress and its notices (`patchParts.ts`) are a lazy chunk (grid chunk budget).
 */

/**
 * Ceiling of cells per `PATCH …/cells` — a mirror of `PatchCellsRequest.MaxCells` (`WR-11`).
 *
 * ⚠ The ceiling is not exposed in the contract (OpenAPI) — only in the failure text (`err.ECR-REQ-0422.patchTooLarge`, `max`).
 * So — one constant here, and both the split and the guard in tests take it (`patchParts.test.ts`, reads the `.cs`).
 */
export const PatchCellsMaxCells = 50_000;

/**
 * What happened to one part.
 *
 * - `saved` — the server accepted;
 * - `refused` — rejection (the reason has already been shown by the saver: grid banner or toast);
 * - `waiting` — "data busy", the retry is already scheduled (`scheduleBusyRetry`): the person does not see an error, only the
 *   "waiting" state — and the text about the rest must say exactly that, not "see the error".
 */
export type PartResult = 'saved' | 'refused' | 'waiting';

/** Summary of saving in parts. */
export interface PartsOutcome {
  /** Cells in the batch. */
  readonly total: number;
  /** Cells the server ACCEPTED (sum of successful parts). */
  readonly saved: number;
  /**
   * Cells that did NOT go because the person has already changed or cancelled them while the previous parts were running: their new value
   * will be carried by regular autosave as soon as the rows free up.
   */
  readonly superseded: number;
  /** Parts in the batch. */
  readonly parts: number;
  /** Number (from zero) of the part where we stopped; `null` — all passed. */
  readonly failedPart: number | null;
  /** Why we stopped; `null` — did not stop. `left` — the document was closed in the middle of the batch. */
  readonly stoppedBy: 'refused' | 'waiting' | 'left' | null;
}

export interface SaveInPartsOptions {
  /** The slice — for reconciling unsent parts with the store and for one toast per slice. */
  readonly tableInstanceId: number;
  readonly periodKey: number;
  /**
   * The slice cache at the moment of sending a PART: the previous part's response has already raised the row versions in it
   * (`applyPatchLocally`), and the next takes them from there (`B-09`, `withKnownVersions`).
   */
  readonly slice: () => TableSliceDto | undefined;
  /** Versions the person chose explicitly ("Keep mine") — as in the saver. */
  readonly versionOverrides?: ReadonlyMap<string, string> | undefined;
  /** Part ceiling (tests); by default — `PatchCellsMaxCells`. */
  readonly max?: number;
}

/** How many batches in parts are currently running (for `flushAutosaveAndSettle`: exit waits while a batch is running). */
let running = 0;

/** Whether at least one batch in parts is currently running. */
export function isSavingInParts(): boolean {
  return running > 0;
}

export function stopOf(result: PartResult): PartsOutcome['stoppedBy'] {
  return result === 'saved' ? null : result;
}

/**
 * Sends a batch: as one request within the ceiling, otherwise in sequential parts (`patchParts.sendParts`).
 *
 * ⚠ The split could not be loaded: the batch goes as one request. The server refuses it by size (`patchTooLarge`), so the person
 * sees an ordinary refusal and the edits stay unsaved with a retry - nothing is lost and nothing is silent.
 *
 * @param send Sends ONE part and returns what happened to it (it shows a failure itself — grid banner or toast).
 */
export async function saveInParts(
  edits: readonly PendingEdit[],
  send: (part: PendingEdit[]) => Promise<PartResult>,
  options: SaveInPartsOptions,
): Promise<PartsOutcome> {
  const total = edits.length;

  // F381: numbers typed under different versions of the template do not share a request: the server refuses the former ones, and they stay
  // typed; the others are saved. Which version is the older one can't be told by its id. ⚠ Normally `computedEditsOf` has held the former ones
  // already; this is for a table whose columns are not loaded.
  const typed = byVersion(edits);
  if (typed.others.length > 0) {
    const first = await saveInParts(typed.first, send, options);
    const rest = await saveInParts(withKnownVersions(typed.others, options.slice(), options.versionOverrides), send, options);

    return {
      total,
      saved: first.saved + rest.saved,
      superseded: first.superseded + rest.superseded,
      parts: first.parts + rest.parts,
      failedPart: first.failedPart ?? (rest.failedPart === null ? null : first.parts + rest.failedPart),
      stoppedBy: first.stoppedBy ?? rest.stoppedBy,
    };
  }

  if (total > (options.max ?? PatchCellsMaxCells)) {
    const document = currentDocumentId();
    running += 1;
    try {
      const parts = await import('./patchParts').catch(() => null);
      if (parts !== null) return await parts.sendParts(edits, send, options, document);
    } finally {
      running -= 1;
    }
  }

  const result = total === 0 ? 'saved' : await send([...edits]);

  return {
    total,
    saved: result === 'saved' ? total : 0,
    superseded: 0,
    parts: total === 0 ? 0 : 1,
    failedPart: result === 'saved' ? null : 0,
    stoppedBy: stopOf(result),
  };
}
