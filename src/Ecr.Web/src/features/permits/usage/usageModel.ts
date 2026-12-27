import { parseDateOnly } from '@/shared/format/dateOnly';
import { formatDate } from '@/shared/format/datetime';
import { formatNumber } from '@/shared/format/number';
import type { ProjectPeriodName } from '@/features/projects/projectPeriodName';
import { t } from '@/shared/i18n';
import type { PermitUsage, PermitUsageItem } from '../api/usagesApi';
import { localName } from '../permit/names';

/*
 * Pure model of the "Used in" tab of the permit card (PERMIT-USAGE, plan item 3): the address of a place in a document, the "where"
 * and "which field" labels, the period filter options. Nothing from React or network — checked without a renderer.
 */

/**
 * Kind of place from the contract (`PermitUsageKinds`): header field, row cell or permit history entry (B128c: a "from date" segment
 * of a header or row field, part of a split month; `tableCode === null` — a header field entry).
 */
export const UsageKind = { Header: 'header', Cell: 'cell', History: 'history' } as const;

/** Place in a table row: a cell or a row history entry (not the header). */
function isRowPlace(item: PermitUsageItem): boolean {
  return item.kind === UsageKind.Cell || (item.kind === UsageKind.History && item.tableCode !== null);
}

/** Tab address parameter with the period filter (`?tab=usage&period=202606`). */
export const UsagePeriodParam = 'period';

/** Table row key: document + kind + period + sheet/table/row + field (one place - one row). */
export function usageKey(item: PermitUsageItem): string {
  return [
    item.documentId,
    item.kind,
    item.periodKey ?? '',
    item.sheetCode ?? '',
    item.tableCode ?? '',
    item.rowKey ?? '',
    item.fieldCode,
    item.validFrom ?? '',
  ].join('|');
}

/**
 * Address of a place in a document. The header belongs to the document as a whole - the document only. A cell - period, sheet and table
 * in the address (`FR-14.29`: a link without them opens a different period and a different sheet than the one meant).
 * B128c: a row-history segment has no period of its own — the tab filter period is taken, and without a filter — the server `linkPeriodKey`
 * (B136: the earliest period where the row is alive, the entry is valid and the column is visible to this reader). ⛔ NOT the `validFrom` month:
 * for a reader with the "from the current period" scope it may be unavailable. Without `linkPeriodKey` — no period is set.
 *
 * ⛔ A literal, not `generatePath`: `features` do not import `app` (`ClientLayerRulesTests`).
 */
export function usageHref(item: PermitUsageItem, filterPeriod: number | null = null): string {
  const base = `/documents/${String(item.documentId)}`;
  if (!isRowPlace(item)) return base;

  const params = new URLSearchParams();
  const period = item.periodKey ?? (item.kind === UsageKind.History ? (filterPeriod ?? item.linkPeriodKey ?? null) : null);
  if (period !== null) params.set('periodKey', String(period));
  if (item.sheetCode !== null) params.set('sheet', item.sheetCode);
  if (item.tableCode !== null) params.set('table', item.tableCode);

  return params.size > 0 ? `${base}?${params.toString()}` : base;
}

/** "Where": "Document header" for the header; "sheet · table" for a cell (names in the user's language, otherwise codes). */
export function wherePrimary(item: PermitUsageItem): string {
  if (!isRowPlace(item)) return t('permits.usage.header');

  const sheet = (item.sheetNameL10n !== null ? localName(item.sheetNameL10n) : '') || (item.sheetCode ?? '');
  const table = (item.tableNameL10n !== null ? localName(item.tableNameL10n) : '') || (item.tableCode ?? '');

  return [sheet, table].filter((part) => part !== '').join(' · ');
}

/**
 * Second "where" line: the row number as a person counts it (`Row 1` for the first); for the header - nothing.
 * ⚠ The server `rowOrdinal` counts from 0 (live stand: the first row of a dynamic table - 0), so +1 is shown.
 */
export function whereSecondary(item: PermitUsageItem): string | null {
  if (item.kind === UsageKind.History) {
    const row = item.tableCode === null ? null : rowText(item);

    return [row, historyFromText(item)].filter((part): part is string => part !== null && part !== '').join(' · ');
  }
  if (item.kind !== UsageKind.Cell) return null;

  return rowText(item);
}

function rowText(item: PermitUsageItem): string | null {
  if (item.rowOrdinal !== null) return t('permits.usage.row', { row: item.rowOrdinal + 1 });

  return item.rowKey;
}

/** B128c: "in history from <date>" for a permit history entry; a date that could not be parsed is shown as is. */
export function historyFromText(item: PermitUsageItem): string | null {
  if (item.kind !== UsageKind.History || item.validFrom === null || item.validFrom === undefined) return null;
  const parsed = parseDateOnly(item.validFrom);

  return t('permits.usage.historyFrom', { date: parsed === null ? item.validFrom : formatDate(parsed) });
}

/** Label of a header field or column in the user's language; without a label - the code. */
export function fieldLabel(item: PermitUsageItem): string {
  return localName(item.fieldLabelL10n) || item.fieldCode;
}

/**
 * Filter options: the periods present in the list of places, from newest to oldest. One key has several names when a permit is used in projects of
 * months and of quarters: the option chooses all of them, so it says all of them.
 */
export function periodOptions(items: readonly PermitUsageItem[], nameOf: ProjectPeriodName): { value: string; label: string }[] {
  const names = new Map<number, Set<string>>();
  for (const item of items) {
    if (item.periodKey === null) continue;
    const known = names.get(item.periodKey) ?? new Set<string>();
    names.set(item.periodKey, known.add(nameOf(item.periodKey, item)));
  }

  return [...names].sort(([a], [b]) => b - a).map(([key, labels]) => ({ value: String(key), label: [...labels].join(' / ') }));
}

/** Period from the address: only a whole `YYYYNN` (otherwise there is no filter, instead of a request with `NaN`). */
export function parsePeriodParam(raw: string | null): number | null {
  if (raw === null || !/^\d{5,6}$/.test(raw)) return null;

  return Number(raw);
}

/** B128c: all places of the list — fields and cells plus permit history entries. */
export function placeCount(data: PermitUsage): number {
  return data.linkCount + data.historyLinkCount;
}

/**
 * Summary above the table: documents (B56 — documents, not history segments: the server counts a document once, however many
 * places or segments it has), places (B128c — fields, cells and history entries) and, if the permit stands in the permit history of
 * documents, — in how many documents (documents, not entries).
 */
export function summaryText(data: PermitUsage): string {
  const summary = t('permits.usage.summary', {
    documents: formatNumber(data.documentCount),
    links: formatNumber(placeCount(data)),
  });
  if (data.historyDocumentCount <= 0) return summary;

  return `${summary} · ${t('permits.usage.summaryHistory', { history: formatNumber(data.historyDocumentCount) })}`;
}
