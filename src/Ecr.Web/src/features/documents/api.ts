import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { tableStatusKey } from './tableStatusKey';

/**
 * Fill state of one document table (`BE-10`).
 *
 * ⚠ The type comes from the GENERATED schema, not hand-written. Hand-written
 * response types are exactly what caused `A7-34`/`A7-35`/`A7-36`: a field named differently than on
 * the server breaks nothing — it is simply `undefined`, while the compiler promised
 * a number.
 */
export type TableStatus = components['schemas']['TableStatusDto'];

/**
 * Status of the document tables for a period.
 *
 * ⛔ The address is written IN FULL next to the `apiFetch` call, not assembled
 * from a helper. The guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks in the
 * client code for exactly the `/api/v1/…` literals together with a function nearby; a prefix extracted into a
 * helper would make the action "unreachable from the UI" for the guard.
 */
export function tableStatus(documentId: number, periodKey: number): Promise<TableStatus[]> {
  return apiFetch<TableStatus[]>(
    `/api/v1/documents/${String(documentId)}/tables/status?periodKey=${String(periodKey)}`,
  );
}

/**
 * Fill state of the document tables.
 *
 * ⚠ The query key is SEPARATE from `['document-tables', …]`: the document structure
 * is read once on open, while the fill state changes after every
 * cell write. A shared key would mean either re-reading the structure for the
 * counter, or a counter frozen at the moment the page was opened.
 */
export function useTableStatus(
  documentId: number,
  periodKey: number,
): UseQueryResult<TableStatus[]> {
  return useQuery({
    queryKey: tableStatusKey(documentId, periodKey),
    queryFn: () => tableStatus(documentId, periodKey),
  });
}

/** How many tables are completely filled and how many there are in total. */
interface FillSummary {
  /** Tables in which all cells that a person has to fill are filled. */
  filled: number;

  /** Tables where there is something for a person to fill (`inputCells > 0`, `R-13`). */
  total: number;

  /**
   * ✎ 12.11 (U3, live pass W15r: "0 of 49" on a document with data in many tables): tables with at least one
   * entered value. "Completely" requires EVERY input cell, optional ones too, so on live data it is almost
   * always 0 — and without this number the caption read as "nothing entered".
   */
  withData: number;

  /**
   * Whether there is at least one violation of level `Error`.
   *
   * ⛔ `null` — the document was NOT CHECKED for this period, which is not the same as
   * "no violations". A green state under an unchecked document is the same
   * untruth as `A7-28`: people rely on it when submitting reports.
   */
  hasErrors: boolean | null;
}

/**
 * Reduces the table list to "68 of 91".
 *
 * ⛔ `R-13`. A table WITHOUT any input cell (`inputCells === 0` — all
 * formula-based, closed by a period rule, or dynamic with no rows) used to be
 * considered FILLED — "nothing to fill, hence filled". On an empty
 * document this gave "Tables filled completely: 92 of 92": a number
 * relied on when deciding whether to submit the report. Now such a table is in NEITHER
 * the numerator NOR the denominator: only tables where there is something for a person to
 * fill are counted — and the document still reaches 100 % when everything
 * that can be filled is filled.
 */
export function summarize(tables: readonly TableStatus[]): FillSummary {
  const validated = tables.some((table) => table.errorCount !== null);
  const toFill = tables.filter((table) => table.inputCells > 0);

  return {
    filled: toFill.filter((table) => table.filledCells >= table.inputCells).length,
    total: toFill.length,
    withData: toFill.filter((table) => table.filledCells > 0).length,
    hasErrors: validated ? tables.some((table) => (table.errorCount ?? 0) > 0) : null,
  };
}

/** Document list row (`hasLateEdits` — `BE-09b`); type — from the generated schema. */
export type DocumentSummary = components['schemas']['DocumentSummary'];

/*
 * ✎ Budget D-132: the list summary (`useDocumentListSummary`) lives in `./listSummary`: it is used by the shell menu badge,
 * and a static import of THIS file put the whole documents API into the entry chunk of every route. Re-export — for existing
 * imports.
 */
export { useDocumentListSummary, type DocumentListSummaryPolicy } from './listSummary';
