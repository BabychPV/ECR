import type { TableSliceDto } from '@/api/types';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { formatDateTime, formatNumber } from '@/shared/format';
import { manualCellOf, type FormulaManualCell } from './formulaOverride';

/**
 * ✎ D-603 (крок 7): комірки, прив'язані до PI, на сітці — позначка «PI», підказка «звідки значення», ручне значення
 * замість PI і повернення значення PI.
 *
 * ⚠ Механіка правки — ТА САМА, що в D-461 (`formulaOverride.ts`): сервер кладе PI-комірки в
 * `formulaOverride.overridableCells`, ручне значення — у `manualCells` з `source = "Pi"`, PATCH зі значенням і причиною —
 * ручне, PATCH `null` — повернення значення PI. Тут лише ФОРМУЛЮВАННЯ (PI замість формули) і факти для позначки.
 *
 * ⚡ `CL-03`: колбеки сітки питають на КОЖНУ видиму комірку. `sourceCells` — словник сервера за ключем
 * `"{rowKey}:{columnCode}"` (хеш-доступ O(1), без проходу масивом); `null` — у таблиці немає прив'язок (більшість
 * таблиць), і тоді перевірка коштує одне порівняння. Жодних додаткових запитів.
 */

export type PiSourceCell = components['schemas']['CellSourceSliceDto'];

type SourceSlice = Pick<TableSliceDto, 'sourceCells'>;

function keyOf(rowKey: string, columnCode: string): string {
  return `${rowKey}:${columnCode}`;
}

/** Прив'язка комірки до PI (агрегація, вікно, останнє значення) або `null`. */
export function piSourceOf(slice: SourceSlice, rowKey: string, columnCode: string): PiSourceCell | null {
  const cells = slice.sourceCells;
  if (cells === null || cells === undefined) return null;

  return cells[keyOf(rowKey, columnCode)] ?? null;
}

/** Ручне значення замінює саме PI (а не формулу). */
export function isPiManual(cell: FormulaManualCell | null): boolean {
  return cell !== null && cell.source === 'Pi';
}

/** Комірка «з PI»: діюча прив'язка або ручне значення замість PI (позначка лишається й після зняття прив'язки). */
export function isPiCell(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  rowKey: string,
  columnCode: string,
): boolean {
  return piSourceOf(slice, rowKey, columnCode) !== null || isPiManual(manualCellOf(slice, rowKey, columnCode));
}

/** Назва згортки словами (⚠ кожен ключ — літералом: сторож каталогу розбирає лише так). */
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

/** Що замінює ручне значення в наборі комірок: лише формули, лише PI чи і те, і те (формулювання діалогу й кнопки). */
export type OverrideKind = 'Formula' | 'Pi' | 'Mixed';

export function overrideKindOf(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  cells: readonly { rowKey: string; columnCode: string }[],
): OverrideKind {
  // ⚡ Таблиця без прив'язок — без проходу набором.
  if ((slice.sourceCells === null || slice.sourceCells === undefined) && !hasPiManual(slice)) return 'Formula';

  let pi = 0;
  for (const cell of cells) if (isPiCell(slice, cell.rowKey, cell.columnCode)) pi++;

  return pi === 0 ? 'Formula' : pi === cells.length ? 'Pi' : 'Mixed';
}

function hasPiManual(slice: Pick<TableSliceDto, 'formulaOverride'>): boolean {
  const manual = slice.formulaOverride?.manualCells;

  return manual !== undefined && Object.values(manual).some((cell) => cell.source === 'Pi');
}

/** Підпис кнопки повернення: «Повернути формулу» / «Повернути значення з PI» / «Повернути обчислені значення (N)». */
export function restoreLabelOf(kind: OverrideKind, count: number): string {
  if (kind === 'Pi') return count > 1 ? t('grid.pi.restoreMany', { count }) : t('grid.pi.restore');
  if (kind === 'Mixed') return t('grid.pi.restoreMixed', { count });

  return count > 1 ? t('grid.formulaOverride.restoreMany', { count }) : t('grid.formulaOverride.restore');
}

/** Відмова «нове значення в ручній комірці, яку вже не можна замінювати» — словами того, що там замінено. */
export function restoreOnlyText(kind: OverrideKind): string {
  return kind === 'Pi' ? t('grid.pi.restoreOnly') : t('grid.formulaOverride.restoreOnly');
}
