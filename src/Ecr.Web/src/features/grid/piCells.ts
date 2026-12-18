import { useEffect, useState } from 'react';
import type { TableSliceDto } from '@/api/types';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import type { FormulaManualCell } from './formulaOverride';

/**
 * ✎ D-603 (крок 7): комірки, прив'язані до PI, на сітці — позначка «PI», ручне значення замість PI і повернення.
 *
 * ⚠ Механіка правки — ТА САМА, що в D-461 (`formulaOverride.ts`): сервер кладе PI-комірки в
 * `formulaOverride.overridableCells`, ручне значення — у `manualCells` з `source = "Pi"`, PATCH зі значенням і причиною —
 * ручне, PATCH `null` — повернення значення PI. Тут лише факти для позначки й вибір формулювання.
 *
 * ⚡ `CL-03`: колбеки сітки питають на КОЖНУ видиму комірку. `sourceCells` — словник сервера за ключем
 * `"{rowKey}:{columnCode}"` (хеш-доступ O(1), без проходу масивом); `null` — у таблиці немає прив'язок (більшість
 * таблиць), і тоді перевірка коштує одне порівняння. Жодних додаткових запитів.
 *
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`, `revo-grid.entry.js`): тексти підказок PI (числа, дати, згортки)
 * і формулювання кнопок PI — у лінивому `piCellText.ts`. Він вантажиться, лише коли в зрізі є PI-комірки; до того
 * комірка має позначку й загальну підказку ручного значення, а не порожнечу.
 */

export type PiSourceCell = components['schemas']['CellSourceSliceDto'];

/** Лінивий модуль текстів PI. */
export type PiText = typeof import('./piCellText');

let loaded: PiText | null = null;
let loading: Promise<PiText> | null = null;

/** Тексти PI, якщо модуль уже завантажено (кеш модуля), інакше `null`. */
export function loadedPiText(): PiText | null {
  return loaded;
}

/** Завантажує тексти PI (один раз на застосунок). */
export function loadPiText(): Promise<PiText> {
  return (loading ??= import('./piCellText').then((module) => (loaded = module)));
}

/** Ручне значення замінює саме PI (а не формулу). */
export function isPiManual(cell: FormulaManualCell | null): boolean {
  return cell?.source === 'Pi';
}

/**
 * Тексти PI для сітки: вантажить модуль, лише коли в зрізі є прив'язки (`sourceCells`); після завантаження —
 * перемальовування. Ручне замість PI без діючої прив'язки до того має загальну підказку ручного значення.
 */
export function usePiText(sources: TableSliceDto['sourceCells']): PiText | null {
  const needed = sources !== null && sources !== undefined;
  const [text, setText] = useState(loaded);

  useEffect(() => {
    if (needed && text === null) void loadPiText().then(setText);
  }, [needed, text]);

  return text;
}

/** Прив'язка комірки до PI (згортка, вікно, останнє значення) або `null`. */
export function piSourceOf(slice: Pick<TableSliceDto, 'sourceCells'>, rowKey: string, columnCode: string): PiSourceCell | null {
  return slice.sourceCells?.[`${rowKey}:${columnCode}`] ?? null;
}

/** Що замінює ручне значення в наборі комірок: лише формули, лише PI чи і те, і те (формулювання діалогу й кнопки). */
export type OverrideKind = 'Formula' | 'Pi' | 'Mixed';

/** Вид набору (`piCellText.overrideKindOf`); тексти PI ще не завантажено (у зрізі немає PI-комірок) — `Formula`. */
export function overrideKindOf(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  cells: readonly { rowKey: string; columnCode: string }[],
): OverrideKind {
  return loaded === null ? 'Formula' : loaded.overrideKindOf(slice, cells);
}

/** Підпис кнопки повернення: «Повернути формулу» / «Повернути значення з PI» / «Повернути обчислені значення (N)». */
export function restoreLabelOf(kind: OverrideKind, count: number): string {
  if (kind !== 'Formula' && loaded !== null) return loaded.piRestoreLabel(kind, count);

  return count > 1 ? t('grid.formulaOverride.restoreMany', { count }) : t('grid.formulaOverride.restore');
}
