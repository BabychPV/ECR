import type { RegistryEntryDto } from '@/api/types';
import { registryEntryUsage, registryUsage, type UsageResponse } from '@/features/registries/api';
import {
  getRegistryRows,
  type RegistryRow,
  type RegistryRowsQuery,
  type RegistryRowsPage,
} from '@/features/registries/rows/api';

/**
 * "Where used" for ONE registry entry (FR-8.14) — assembled from three reads.
 *
 * ⛔ `GET /registries/{code}/usage` answers about the REGISTRY (which fields, columns and substances may
 * reference it); `GET /registries/{code}/entries/{id}/usage` — about the ENTRY: documents in whose cells or
 * header it stands (only those visible to the reader); `GET …/rows` — entries of other registries. What none
 * of them lists is named directly as "the server does not list" — not "zero".
 * Saying "not used" where we simply did not ask is the most expensive of errors (`L10`).
 */

/** How many referencing entries to read from one field (page of `…/rows`). */
export const ReferencingRowsLimit = 20;

/** A field of another (or the same) registry that is a `Lookup` to this registry. */
export interface ReferencingField {
  /** Code of the registry that owns the field. */
  readonly registryCode: string;
  /** Field code. */
  readonly fieldCode: string;
  /** Route to the owner registry description (from the server response). */
  readonly route: string | null;
}

/** Result of reading the entries of one field: either rows or a refusal of exactly this read. */
export type FieldReferences =
  | { readonly field: ReferencingField; readonly status: 'ok'; readonly rows: readonly RegistryRow[]; readonly total: number }
  | { readonly field: ReferencingField; readonly status: 'error'; readonly error: unknown };

/** A methodology that declares this entry a substance. */
export interface SubstanceUse {
  readonly id: string;
  readonly route: string | null;
}

/** A template column that takes its value from this registry (registry-level context). */
export interface ColumnUse {
  readonly id: string;
  readonly label: string;
  readonly route: string | null;
}

/** A document in whose cells or header the entry stands. */
export interface DocumentUse {
  readonly id: string;
  /** Document business key. */
  readonly label: string;
  /** Project name of the document; `null` — none. */
  readonly name: string | null;
  readonly route: string | null;
}

/** The assembled report on an entry. */
export interface EntryUsageReport {
  /** The first documents with the entry (visible to the reader). */
  readonly documents: readonly DocumentUse[];
  /** How many such documents there are in total (not only those shown). */
  readonly documentsTotal: number;
  /** Entries of registries that reference this entry by a `Lookup` field, by field. */
  readonly fields: readonly FieldReferences[];
  /** Child entries of the hierarchy (`parentEntryId`). */
  readonly children: readonly RegistryEntryDto[];
  /** Methodology substances that point exactly at this entry. */
  readonly substances: readonly SubstanceUse[];
  /** Template columns that take values from the registry. */
  readonly columns: readonly ColumnUse[];
  /** Whether registry values already lie in documents (registry level, not entry level). */
  readonly dataInDocuments: boolean;
  /**
   * The registry-level list was truncated by the server (`total > items.length`): some fields, columns
   * or substances may not have made it into the report. It is shown, not silent.
   */
  readonly truncated: boolean;
}

/** Loading dependencies — for tests without network. */
export interface EntryUsageDeps {
  readonly usage: (code: string) => Promise<UsageResponse>;
  readonly rows: (code: string, query: RegistryRowsQuery) => Promise<RegistryRowsPage>;
  readonly documents: (code: string, entryId: number) => Promise<UsageResponse>;
}

const NetworkDeps: EntryUsageDeps = { usage: registryUsage, rows: getRegistryRows, documents: registryEntryUsage };

/**
 * Parses the `registryField` label — `OWNER.FIELD` (`RegistryStore.FindUsageAsync`).
 *
 * ⚠ Split by the LAST dot: a registry code can theoretically contain a dot, a field code cannot
 * (expression identifier). A label without a dot or with an empty part — `null`: inventing
 * a registry to ask is not allowed.
 */
export function parseFieldLabel(label: string): { registryCode: string; fieldCode: string } | null {
  const dot = label.lastIndexOf('.');
  if (dot <= 0 || dot === label.length - 1) return null;

  return { registryCode: label.slice(0, dot), fieldCode: label.slice(dot + 1) };
}

/**
 * Assembles the report for an entry.
 *
 * ⛔ A refusal to read ONE field (the owner registry is forbidden to the user — `404` S18, or
 * anything else) does not fail the report and does not become "no references": the group shows its own
 * error, the rest — their rows. A refusal of the registry-level report fails everything — without it we do not know
 * WHERE to look, and any answer would be silently incomplete.
 *
 * ⚠ Referencing entries are read at `asOf` (today): `…/rows` shows the rows the picker sees —
 * valid, active, not deleted. References from retired entries are not visible here; this is stated
 * on screen.
 */
export async function loadEntryUsage(
  registryCode: string,
  entry: Pick<RegistryEntryDto, 'id' | 'code'>,
  siblings: readonly RegistryEntryDto[],
  asOf: string,
  deps: EntryUsageDeps = NetworkDeps,
): Promise<EntryUsageReport> {
  // ⛔ A refusal of the documents report fails the report too: "not found in documents" on a refusal is a false "not used".
  const [usage, documents] = await Promise.all([
    deps.usage(registryCode),
    deps.documents(registryCode, entry.id),
  ]);

  const referencing: ReferencingField[] = [];
  for (const item of usage.items) {
    if (item.kind !== 'registryField') continue;
    const parsed = parseFieldLabel(item.label);
    if (parsed !== null) referencing.push({ ...parsed, route: item.route });
  }

  const fields = await Promise.all(
    referencing.map(async (field): Promise<FieldReferences> => {
      try {
        const page = await deps.rows(field.registryCode, {
          asOf,
          fields: { [field.fieldCode]: String(entry.id) },
          limit: ReferencingRowsLimit,
        });

        // ⛔ A field that references its own registry (hierarchy by a field) does not count the entry itself:
        // "an entry references itself" is not a dependency that must be removed before a change.
        const rows = page.items.filter(
          (row) => !(field.registryCode === registryCode && row.id === entry.id),
        );
        const self = page.items.length - rows.length;

        return { field, status: 'ok', rows, total: Math.max(rows.length, (page.totalCount ?? page.items.length) - self) };
      } catch (error: unknown) {
        return { field, status: 'error', error };
      }
    }),
  );

  // ⚠ The `methodologySubstance` label is the entry CODE (`RegistryStore`): this is how the substance is bound exactly
  // to this entry, and not to the registry in general.
  const substances = usage.items
    .filter((item) => item.kind === 'methodologySubstance' && item.label === entry.code)
    .map((item) => ({ id: item.id, route: item.route }));

  const columns = usage.items
    .filter((item) => item.kind === 'templateColumn')
    .map((item) => ({ id: item.id, label: item.label, route: item.route }));

  return {
    documents: documents.items.map((item) => ({
      id: item.id,
      label: item.label,
      name: item.name ?? null,
      route: item.route ?? null,
    })),
    documentsTotal: documents.total,
    fields,
    children: siblings.filter((candidate) => candidate.parentEntryId === entry.id),
    substances,
    columns,
    dataInDocuments: usage.items.some((item) => item.kind === 'data'),
    truncated: usage.total > usage.items.length,
  };
}

/** Whether there is at least one reference to the entry found BY NAME (registry columns are not references to the entry). */
export function hasNamedReferences(report: EntryUsageReport): boolean {
  return (
    report.documents.length > 0 ||
    report.children.length > 0 ||
    report.substances.length > 0 ||
    report.fields.some((group) => group.status === 'ok' && group.total > 0)
  );
}
