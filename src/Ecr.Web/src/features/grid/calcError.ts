import type { TableSliceDto } from '@/api/types';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { isOpaqueRowKey } from './rowKeyText';
import { formatDateTime } from '@/shared/format/datetime';
import { periodNameOf, type PeriodName } from '@/features/documents/documentPeriod';

/**
 * ✎ C-1 (D-475): cell formula error state (server: `slice.calcErrors`, key `"{rowKey}:{columnCode}"`).
 *
 * ⛔ The cell value does NOT change on error — the grid shows the last correct one, and the mark says it is not
 * updated: its own error (`Error`) or "not updated because of an error in …" (`Blocked`). The reason and time are in words.
 */
export type CellCalcError = components['schemas']['CellCalcErrorDto'];

/**
 * fx-approved-month-mark: the code of a mark, not of an error — the month is approved, its number stays, but calculated today it would be another
 * one (server: `FormulaError.ApprovedCode`). A warning: it blocks nothing.
 */
export const ApprovedNumberCode = '#APPROVED';

/** The same in a cell that had no number when its month was approved (server: `FormulaError.NotCalculatedCode`): it is empty and says why. */
export const NotCalculatedCode = '#NOTCALCULATED';

/** A number all months of the year share, kept because some of them are approved (server: `FormulaError.YearApprovedCode`). */
export const YearNumberCode = '#YEARAPPROVED';

/** Whether an entry is the mark of an approved number. */
export function isApprovedNumber(error: { readonly errorCode: string }): boolean {
  return error.errorCode === ApprovedNumberCode;
}

/** Whether an entry is the mark of a number that was not calculated because its month is approved. */
export function isNotCalculated(error: { readonly errorCode: string }): boolean {
  return error.errorCode === NotCalculatedCode;
}

/** Whether an entry is the mark of a number that all months share. */
export function isYearNumber(error: { readonly errorCode: string }): boolean {
  return error.errorCode === YearNumberCode;
}

/** Whether an entry is a mark of an approved month at all: a warning, never an error. */
export function isMark(error: { readonly errorCode: string }): boolean {
  return isApprovedNumber(error) || isNotCalculated(error) || isYearNumber(error);
}

/** Cell error state; `null` — no error. */
export function calcErrorOf(
  slice: Pick<TableSliceDto, 'calcErrors'>,
  rowKey: string,
  columnCode: string,
): CellCalcError | null {
  return slice.calcErrors?.[`${rowKey}:${columnCode}`] ?? null;
}

/** Registry search that found nothing; the server names it only to a person who may read that registry. */
type RegistryMiss = components['schemas']['RegistryMissDto'];

/** The reason in words; keys are literals (the `EndpointCoverageTests` guard does not accept keys built from variables). */
export function calcErrorCause(code: string, miss?: RegistryMiss | null): string {
  if (miss !== null && miss !== undefined) {
    return t('grid.calcError.cause.notFoundInRegistry', { registry: miss.registry, value: miss.value });
  }

  switch (code) {
    case '#DIV/0':
      return t('grid.calcError.cause.divideByZero');
    case '#REF':
      return t('grid.calcError.cause.badReference');
    case '#VALUE':
      return t('grid.calcError.cause.badValue');
    case '#UNIT':
      return t('grid.calcError.cause.badUnit');
    case '#BUDGET':
      return t('grid.calcError.cause.budget');
    case '#N/A':
      return t('grid.calcError.cause.notAvailable');
    case '#MULTI':
      return t('grid.calcError.cause.multipleMatches');
    case '#FORMULA':
      return t('grid.calcError.cause.unreadable');
    default:
      return t('grid.calcError.cause.other', { code });
  }
}

/** Source cell address in words: "table · column (row)". */
export function calcErrorSourceText(source: components['schemas']['FormulaErrorSourceDto']): string {
  // ✎ integ-row-label-messages: the service GUID row key (of a row added by a person) does not go into the address.
  return isOpaqueRowKey(source.rowKey)
    ? `${source.tableCode} · ${source.columnCode}`
    : `${source.tableCode} · ${source.columnCode} (${source.rowKey})`;
}

/** Changed cell of a mark: usually in another period, so the period is named. */
export function changedCellText(source: components['schemas']['FormulaErrorSourceDto'], nameOf: PeriodName = periodNameOf): string {
  const cell = calcErrorSourceText(source);
  return source.periodKey === null || source.periodKey === undefined ? cell : `${cell} · ${nameOf(source.periodKey)}`;
}

/** Hint text (`title`): the state — in words, not only a line. */
export function calcErrorHint(error: CellCalcError, nameOf: PeriodName = periodNameOf): string {
  const when = formatDateTime(error.since);
  if (isNotCalculated(error)) return t('grid.calcError.notCalculated', { when });
  if (isYearNumber(error)) return t('grid.calcError.yearNumber', { when });
  if (isApprovedNumber(error)) {
    return error.source === null || error.source === undefined
      ? t('grid.calcError.approvedHidden', { when })
      : t('grid.calcError.approved', { source: changedCellText(error.source, nameOf), when });
  }

  if (error.kind === 'Blocked') {
    const source = error.source;
    return source === null || source === undefined
      ? t('grid.calcError.blockedHidden', { when })
      : t('grid.calcError.blocked', { source: calcErrorSourceText(source), when });
  }

  return t('grid.calcError.error', { cause: calcErrorCause(error.errorCode, error.miss), when });
}
