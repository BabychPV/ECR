import { t } from '@/shared/i18n';
import { formatDateTime, formatNumber } from '@/shared/format';
import type { TableSliceDto } from '@/api/types';
import { manualCellOf, type FormulaManualCell } from './formulaOverride';
import { isPiManual, piSourceOf, type OverrideKind, type PiSourceCell } from './piCells';

/**
 * ✎ D-603 (крок 7): тексти PI-комірок сітки — ЛІНИВИЙ модуль (`piCells.ts: loadPiText`), щоб не важчав чанк сітки.
 * ⚠ Кожен ключ — літералом: сторож каталогу розбирає лише так.
 */

/** Назва згортки словами. */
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

/** Значення PI (decimal рядком) мовою інтерфейсу; нечислове — як є. */
function piNumber(value: string): string {
  const number = Number(value);

  return Number.isFinite(number) ? formatNumber(number, { maximumFractionDigits: 10 }) : value;
}

/**
 * Підказка прив'язаної комірки: «Значення з PI: x (згортка, проміжок від – до, оновлено коли)», покриття — якщо відоме.
 * Значення ще немає — так і сказано (а не порожнеча без пояснення).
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

/** Підказка ручної комірки замість PI: «Ручне значення замість PI: причина, хто, коли». */
export function piManualHint(cell: FormulaManualCell): string {
  return t('grid.pi.manualHint', {
    reason: cell.reason,
    author: cell.setBy ?? t('grid.formulaOverride.unknownAuthor'),
    when: formatDateTime(cell.setAt),
  });
}

/** Підпис кнопки повернення для PI («Повернути значення з PI») і змішаного набору («обчислені значення»). */
export function piRestoreLabel(kind: Exclude<OverrideKind, 'Formula'>, count: number): string {
  if (kind === 'Mixed') return t('grid.pi.restoreMixed', { count });

  return count > 1 ? t('grid.pi.restoreMany', { count }) : t('grid.pi.restore');
}

/** Комірка «з PI»: діюча прив'язка або ручне значення замість PI (позначка лишається й після зняття прив'язки). */
export function isPiCell(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  rowKey: string,
  columnCode: string,
): boolean {
  return piSourceOf(slice, rowKey, columnCode) !== null || isPiManual(manualCellOf(slice, rowKey, columnCode));
}

/** Що замінює ручне значення в наборі комірок: лише формули, лише PI чи і те, і те. */
export function overrideKindOf(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  cells: readonly { rowKey: string; columnCode: string }[],
): OverrideKind {
  let pi = 0;
  for (const cell of cells) if (isPiCell(slice, cell.rowKey, cell.columnCode)) pi++;

  return pi === 0 ? 'Formula' : pi === cells.length ? 'Pi' : 'Mixed';
}
