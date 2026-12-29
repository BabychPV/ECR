import { overrideReasonText } from '@/features/piData/overrideReason';
import { t } from '@/shared/i18n';
import { formatDateTime, formatNumber } from '@/shared/format';
import type { TableSliceDto } from '@/api/types';
import { manualCellOf, type FormulaManualCell } from './formulaOverride';
import { isPiManual, piSourceOf, type OverrideKind, type PiSourceCell } from './piCells';

/**
 * ✎ D-603 (step 7): the texts of the grid's PI cells are a LAZY module (`piCells.ts: loadPiText`), so that the grid chunk does not get heavier.
 * ⚠ Each key as a literal: the catalog guard parses only that way.
 */

/** Name of the roll-up in words. */
export function aggregationLabel(kind: string): string {
  switch (kind) {
    case 'Sum':
      return t('grid.pi.agg.Sum');
    case 'Avg':
      return t('grid.pi.agg.Avg');
    case 'Min':
      return t('grid.pi.agg.Min');
    case 'Max':
      return t('grid.pi.agg.Max');
    case 'Last':
      return t('grid.pi.agg.Last');
    case 'First':
      return t('grid.pi.agg.First');
    case 'TimeWeightedAvg':
      return t('grid.pi.agg.TimeWeightedAvg');
    case 'TimeIntegral':
      return t('grid.pi.agg.TimeIntegral');
    default:
      return kind;
  }
}

/** PI value (decimal as a string) in the interface language; non-numeric — as is. */
function piNumber(value: string): string {
  const number = Number(value);

  return Number.isFinite(number) ? formatNumber(number, { maximumFractionDigits: 10 }) : value;
}

/**
 * Hint of a bound cell: "Value from PI: x (roll-up, interval from – to, updated when)", coverage — if known.
 * No value yet — it says so (not an emptiness without explanation).
 */
export function piSourceHint(source: PiSourceCell): string {
  const aggregation = aggregationLabel(source.aggregation);
  if (source.piValue === null || source.foldedAt === null) return t('grid.pi.hintNoValue', { aggregation });

  const hint = t('grid.pi.hint', {
    value: piNumber(source.piValue),
    aggregation,
    from: source.windowStart === null ? '' : formatDateTime(source.windowStart),
    to: source.windowEnd === null ? '' : formatDateTime(source.windowEnd),
    when: formatDateTime(source.foldedAt),
  });

  return source.percentGood === null ? hint : `${hint} ${t('grid.pi.coverage', { percent: piNumber(source.percentGood) })}`;
}

/** Hint of a manual cell instead of PI: "Manual value instead of PI: reason, who, when". */
export function piManualHint(cell: FormulaManualCell): string {
  return t('grid.pi.manualHint', {
    reason: overrideReasonText(cell.reason),
    author: cell.setBy ?? t('grid.formulaOverride.unknownAuthor'),
    when: formatDateTime(cell.setAt),
  });
}

/** Label of the revert button for PI ("Revert to the PI value") and for a mixed set ("computed values"). */
export function piRestoreLabel(kind: Exclude<OverrideKind, 'Formula' | 'None'>, count: number): string {
  if (kind === 'Mixed') return t('grid.pi.restoreMixed', { count });

  return count > 1 ? t('grid.pi.restoreMany', { count }) : t('grid.pi.restore');
}

/** A "from PI" cell: an active binding or a manual value instead of PI (the mark stays even after the binding is removed). */
export function isPiCell(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  rowKey: string,
  columnCode: string,
): boolean {
  return piSourceOf(slice, rowKey, columnCode) !== null || isPiManual(manualCellOf(slice, rowKey, columnCode));
}

/** What a manual value replaces in a set of cells: only formulas, only PI, or both. */
export function overrideKindOf(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  cells: readonly { rowKey: string; columnCode: string }[],
): OverrideKind {
  let pi = 0;
  for (const cell of cells) if (isPiCell(slice, cell.rowKey, cell.columnCode)) pi++;

  return pi === 0 ? 'Formula' : pi === cells.length ? 'Pi' : 'Mixed';
}
