import { deletePreference, putPreference, type UserPreference } from './api';

/**
 * One setting synchronised with the server (`BE-20`).
 *
 * ⚠ Grid column widths are separate, in `columnWidthsSync.ts` (`D-201`): a key per
 * table and a deferred write do not fit this single-value model.
 * `sessionStorage` (`lostEdits`, simulation) does not go to the server.
 */
export interface PreferenceBinding {
  /** Key on the server. */
  readonly key: string;
  /** The user's local CHOICE; `undefined` — there was no choice. */
  stored(): unknown;
  /** Applies the server value; `false` — the value is unusable. */
  apply(value: unknown): boolean;
}

/** Write to the server — replaced in tests. */
interface PreferenceTransport {
  put(key: string, value: unknown): Promise<unknown>;
  remove(key: string): Promise<unknown>;
}

const HttpTransport: PreferenceTransport = { put: putPreference, remove: deletePreference };

/**
 * Reconciliation of local settings with the server.
 *
 * Rules:
 * - the server value wins over the local one (`reconcile`);
 * - a local value without a server one is moved to the server once (migration);
 * - the person's choice is written immediately (`changed`), a refusal does not roll it back;
 * - the same choice is not written twice: `known` — the last thing the server has.
 */
export class PreferenceSync {
  /** Key → JSON of the value that (as far as is known) lies on the server. */
  private readonly known = new Map<string, string>();

  /** Keys the person changed BEFORE the server response: their choice is fresher. */
  private readonly touched = new Set<string>();

  constructor(
    private readonly bindings: readonly PreferenceBinding[],
    private readonly transport: PreferenceTransport = HttpTransport,
  ) {}

  /**
   * Applies the `GET` response. Returns the keys whose values were applied.
   *
   * ⚠ `known` is set BEFORE `apply`: applying itself notifies about a «choice»
   * (`setDensity`/`setLanguage`/theme), and without this the echo would go to the server.
   */
  reconcile(server: readonly UserPreference[]): string[] {
    const applied: string[] = [];

    // ⛔ The server response is not our object: a proxy or a stub may return
    // a non-array. An exception here would crash in the shell effect, i.e. a white screen
    // because of a view setting. Unknown server state = do nothing.
    if (!Array.isArray(server)) {
      reportFailure('GET', new TypeError('preferences response is not an array'));
      return applied;
    }

    for (const binding of this.bindings) {
      if (this.touched.has(binding.key)) continue;

      const entry = server.find((item) => item.key === binding.key);

      if (entry !== undefined) {
        this.known.set(binding.key, JSON.stringify(entry.value));
        if (binding.apply(entry.value)) {
          applied.push(binding.key);
          continue;
        }

        // Unusable value on the server: the local one will replace it, and without
        // a local one — we remove it so as not to apply it every time.
        this.known.delete(binding.key);
        if (binding.stored() === undefined) {
          this.transport.remove(binding.key).catch((error: unknown) => {
            reportFailure(binding.key, error);
          });
          continue;
        }
      }

      const local = binding.stored();
      if (local !== undefined) this.send(binding.key, local);
    }

    return applied;
  }

  /** The person chose a value. */
  changed(key: string, value: unknown): void {
    if (this.known.get(key) === JSON.stringify(value)) return;

    this.touched.add(key);
    this.send(key, value);
  }

  private send(key: string, value: unknown): void {
    const json = JSON.stringify(value);
    if (this.known.get(key) === json) return;

    this.known.set(key, json);

    this.transport.put(key, value).catch((error: unknown) => {
      // ⚠ The choice is not rolled back; we only forget that the server has it, so that
      // the next change tries again.
      if (this.known.get(key) === json) this.known.delete(key);
      reportFailure(key, error);
    });
  }
}

/** Silent failure: we do not bother the user, a console line for the developer. */
export function reportFailure(key: string, error: unknown): void {
  if (import.meta.env.DEV) console.warn(`Preference sync failed: ${key}`, error);
}
