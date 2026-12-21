/**
 * Registry of "unsaved-changes sources" for `UnsavedGuard`.
 *
 * ⚠ Why: `shared` is the lower layer and must not know about features. Previously
 * `UnsavedGuard` imported the grid edit store directly; now a feature
 * declares itself a source (`features/grid/autosave.ts`), and the guard asks the registry.
 *
 * ⚠ A module registry, not a React context: the guard already read the module store
 * at call time (`useBlocker` with empty dependencies), so a registry of the same
 * kind needs no provider in `AppLayout` or in tests.
 */

export interface UnsavedSource {
  /** Whether there is currently anything to save. Read at call time. */
  hasUnsaved(): boolean;
  /** How many edits are unsaved — for the dialog text. */
  unsavedCount?(): number;
  /**
   * Save everything and wait for the result.
   * @returns `true` — nothing unsaved remains; `false` — something remains.
   */
  flush?(timeoutMs: number): Promise<boolean>;
}

/** Default time to wait for saving on exit (`D14-12`, step 3). */
export const UnsavedSettleMs = 3_000;

const sources = new Map<string, UnsavedSource>();

/** Registers a source under `id` (re-registration replaces it). Returns an unsubscribe function. */
export function registerUnsavedSource(id: string, source: UnsavedSource): () => void {
  sources.set(id, source);

  return () => {
    if (sources.get(id) === source) sources.delete(id);
  };
}

export function unregisterUnsavedSource(id: string): void {
  sources.delete(id);
}

export function hasUnsavedChanges(): boolean {
  for (const source of sources.values()) if (source.hasUnsaved()) return true;

  return false;
}

/**
 * Whether any source other than the named one has unsaved changes (`F6-05`).
 *
 * ⚠ For a source that needs to know whether someone else will ask the user (e.g. the grid on tab
 * close: otherwise its beacon goes out before the question, and "Stay" leaves its edits with a stale version).
 */
export function hasUnsavedChangesExcept(excludedId: string): boolean {
  for (const [id, source] of sources) if (id !== excludedId && source.hasUnsaved()) return true;

  return false;
}

export function unsavedCount(): number {
  let total = 0;
  for (const source of sources.values()) {
    if (source.hasUnsaved()) total += source.unsavedCount?.() ?? 1;
  }

  return total;
}

/**
 * Saves all sources that have unsaved changes and waits for them.
 *
 * ⚠ A source without `flush` has nothing to save with — that is a failure, not a success: the safe
 * side of the error is the same as for a timeout (the user keeps their data).
 */
export async function flushUnsaved(timeoutMs: number = UnsavedSettleMs): Promise<boolean> {
  const dirty = [...sources.values()].filter((source) => source.hasUnsaved());
  const results = await Promise.all(
    dirty.map(async (source) => (source.flush ? await source.flush(timeoutMs) : false)),
  );

  return results.every(Boolean);
}
