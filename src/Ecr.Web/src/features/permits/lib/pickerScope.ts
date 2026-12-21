// Consumer: PM-07 (permit pages: row form, paste from Excel, wide table).
import type { PermitColumn } from './columns';

/**
 * Three scopes of choice lists (PM-06). A mirror of the mockup's `scopeOf` / `choicesOf` / `optsFor`
 * (`docs/design/permits/screens-permits.js`, README §2a):
 *
 * | Scope      | Where the values come from                          |
 * |------------|-----------------------------------------------------|
 * | `shared`   | a regular registry from "Registries"                |
 * | `type`     | a list only of this permit type (`choice` column)   |
 * | `permit`   | rows of another table OF THE SAME permit            |
 */
export type PickerScope = 'shared' | 'type' | 'permit';

/** Marker in `ref`: a table of the same permit (`StoragePlaces (this permit)`). */
const ThisPermitMarker = /\(this permit\)/i;

/** One choice option. */
export interface PickerOption {
  readonly value: string;
  readonly label: string;
}

/**
 * Value sources for pickers. The key is a registry code (`Substances`) or a permit table
 * (`StoragePlaces`); the values are ready-made labels. The data itself comes from the API at the next step,
 * here is only the choice model.
 */
export interface PickerSources {
  readonly shared?: Readonly<Record<string, readonly string[]>> | undefined;
  readonly permitTables?: Readonly<Record<string, readonly string[]>> | undefined;
}

/** Column list scope. Only `choice` — `type`; `link` — `permit` or `shared` by `ref`. */
export function scopeOf(column: Pick<PermitColumn, 'type' | 'ref'>): PickerScope {
  if (column.type === 'choice') return 'type';
  return column.ref !== undefined && ThisPermitMarker.test(column.ref) ? 'permit' : 'shared';
}

/** Registry/table code from `ref`: the first word (`StoragePlaces (this permit)` → `StoragePlaces`). */
export function refCode(column: Pick<PermitColumn, 'ref'>): string | null {
  const first = (column.ref ?? '').trim().split(/\s+/)[0] ?? '';
  return first === '' ? null : first;
}

/** Values of the "this type only" list. Empty if none are set (no invented values). */
export function choicesOf(column: Pick<PermitColumn, 'choices'>): readonly string[] {
  return column.choices ?? [];
}

/**
 * Picker options of a column. Duplicates and empty labels are dropped, the source order is kept.
 * An unknown registry/table — an empty list, not "Item 1, Item 2" as in the mockup demo.
 */
export function optionsFor(
  column: Pick<PermitColumn, 'type' | 'ref' | 'choices'>,
  sources: PickerSources = {},
): PickerOption[] {
  const scope = scopeOf(column);
  let labels: readonly string[];

  if (scope === 'type') {
    labels = choicesOf(column);
  } else {
    const code = refCode(column);
    const pool = scope === 'permit' ? sources.permitTables : sources.shared;
    labels = code === null ? [] : (pool?.[code] ?? []);
  }

  const seen = new Set<string>();
  const options: PickerOption[] = [];
  for (const raw of labels) {
    const label = raw.trim();
    if (label === '' || seen.has(label)) continue;
    seen.add(label);
    options.push({ value: label, label });
  }
  return options;
}

/**
 * Whether a value can be added "on the fly" from the row form: to a shared registry and to a type list — yes
 * (a shared one needs write permission to the registry, checked by the caller), to a table of the same
 * permit — no: these are rows of another table, they are added there.
 */
export function canAddValueInline(scope: PickerScope): boolean {
  return scope !== 'permit';
}
