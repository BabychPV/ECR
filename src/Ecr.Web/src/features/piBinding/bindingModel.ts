import { EcrApiError } from '@/api/client';
import type { TemplateColumnDto } from '@/api/types';
import { t } from '@/shared/i18n';
import {
  createCellBindings,
  type CellBinding,
  type CreateCellBindingsRequest,
  type CreateCellBindingsResult,
} from './bindingApi';

/**
 * ✎ D-603 крок 8: модель діалогу прив'язки комірки до PI — що прив'язуємо (`BindingTarget`), місячні колонки,
 * відмови по місяцях і пробний запуск (`dryRun`) рядка M1..M12.
 *
 * ⚠ Без React і без Mantine: цей модуль (і `bindingTarget`) імпортує сітка документа, коли під'єднає дію, — у чанк
 * сітки не має потрапити нічого важкого.
 */

/** Місячна колонка таблиці шаблону, яку можна адресувати прив'язкою. */
export interface BindingMonthColumn {
  readonly id: number;
  readonly code: string;
  readonly monthNumber: number;
  /** Колонку обчислює формула — сервер відмовить `bindingTargetIsFormula`. */
  readonly isFormula: boolean;
  /** Колонка числова (`Decimal`/`Int`) — інакше `bindingTargetNotNumeric`. */
  readonly isNumeric: boolean;
}

/** Що відкриває діалог: рядок таблиці (і, можливо, клікнута комірка) або наявна прив'язка на правку. */
export interface BindingTarget {
  readonly tableDefId: number;
  readonly rowKey: string;
  /** Підпис рядка; немає — ключ. */
  readonly rowLabel?: string | null | undefined;
  /** Усі місячні колонки таблиці (M1..M12). */
  readonly monthColumns: readonly BindingMonthColumn[];
  /** Клікнута комірка; `null` — дія рядка (тоді — завжди M1..M12). */
  readonly columnDefId?: number | null | undefined;
  /** Наявна прив'язка — режим правки (`PUT`/`DELETE`). */
  readonly binding?: CellBinding | null | undefined;
  /** Чинні прив'язки таблиці — щоб показати зайняті місяці до запиту. */
  readonly existing?: readonly CellBinding[] | undefined;
  /** Тег, підставлений наперед (сітка, повторне відкриття); людина може змінити. */
  readonly initialSource?: { readonly sourceEntityId: number; readonly sourceField: string } | undefined;
}

/** Відмова для одного місяця: ключ каталогу сервера й готовий текст. */
export interface MonthConflict {
  readonly columnDefId: number;
  readonly messageKey: string;
  readonly text: string;
}

/** Ключі відмов, що стосуються ОДНІЄЇ колонки (сервер кладе її код у `column`). */
export const ColumnConflictKeys: readonly string[] = [
  'err.ECR-INT-0409.bindingTargetIsFormula',
  'err.ECR-INT-0409.bindingTargetHasLegacyMap',
  'err.ECR-INT-0409.bindingCellTaken',
  'err.ECR-INT-0422.bindingNotMonthColumn',
  'err.ECR-INT-0422.bindingTargetNotNumeric',
];

const NumericTypes: readonly string[] = ['Decimal', 'Int'];
const FormulaTypes: readonly string[] = ['Formula', 'Calculated'];

/** Місячні колонки шаблону в порядку місяців. */
export function monthColumnsOf(columns: readonly TemplateColumnDto[]): BindingMonthColumn[] {
  return columns
    .filter((c) => c.isMonthColumn === true && typeof c.monthNumber === 'number' && c.monthNumber >= 1 && c.monthNumber <= 12)
    .map((c) => ({
      id: c.id,
      code: c.code,
      monthNumber: c.monthNumber as number,
      isFormula: c.formulaExpression !== null || FormulaTypes.includes(c.dataType),
      isNumeric: NumericTypes.includes(c.dataType),
    }))
    .sort((a, b) => a.monthNumber - b.monthNumber);
}

/** Колонки, які діалог надішле: увесь рядок або лише клікнута комірка. */
export function targetColumns(target: BindingTarget, applyToRow: boolean): BindingMonthColumn[] {
  const clicked = target.columnDefId ?? null;
  if (applyToRow || clicked === null) return [...target.monthColumns];

  return target.monthColumns.filter((c) => c.id === clicked);
}

/**
 * Текст відмови про колонку — ключем каталогу сервера.
 *
 * ⚠ Кожен ключ — літералом (сторож `EndpointCoverageTests` бачить лише літерали в `t(…)`); невідомий — `null`.
 */
export function conflictText(messageKey: string, params: Record<string, string | number>): string | null {
  switch (messageKey) {
    case 'err.ECR-INT-0409.bindingTargetIsFormula':
      return t('err.ECR-INT-0409.bindingTargetIsFormula', params);
    case 'err.ECR-INT-0409.bindingTargetHasLegacyMap':
      return t('err.ECR-INT-0409.bindingTargetHasLegacyMap', params);
    case 'err.ECR-INT-0409.bindingCellTaken':
      return t('err.ECR-INT-0409.bindingCellTaken', params);
    case 'err.ECR-INT-0422.bindingNotMonthColumn':
      return t('err.ECR-INT-0422.bindingNotMonthColumn', params);
    case 'err.ECR-INT-0422.bindingTargetNotNumeric':
      return t('err.ECR-INT-0422.bindingTargetNotNumeric', params);
    default:
      return null;
  }
}

function conflict(column: BindingMonthColumn, messageKey: string, rowKey: string): MonthConflict {
  return { columnDefId: column.id, messageKey, text: conflictText(messageKey, { column: column.code, rowKey }) ?? messageKey };
}

/**
 * Відмови, відомі ДО запиту: формула, не числова колонка, комірку вже займає чинна прив'язка. Ті самі ключі, що й у
 * сервера, — сервер однаково перевірить усе сам (`dryRun`).
 */
export function localConflicts(target: BindingTarget, columns: readonly BindingMonthColumn[]): Map<number, MonthConflict> {
  const taken = new Set(
    (target.existing ?? []).filter((b) => b.isActive && b.rowKey === target.rowKey).map((b) => b.columnDefId),
  );
  const found = new Map<number, MonthConflict>();
  for (const column of columns) {
    if (column.isFormula) found.set(column.id, conflict(column, 'err.ECR-INT-0409.bindingTargetIsFormula', target.rowKey));
    else if (!column.isNumeric) found.set(column.id, conflict(column, 'err.ECR-INT-0422.bindingTargetNotNumeric', target.rowKey));
    else if (taken.has(column.id)) found.set(column.id, conflict(column, 'err.ECR-INT-0409.bindingCellTaken', target.rowKey));
  }

  return found;
}

function paramsOf(error: EcrApiError): Record<string, string | number> {
  const params: Record<string, string | number> = {};
  for (const [key, value] of Object.entries(error.problem.extensions2 ?? {})) {
    if (typeof value === 'string' || typeof value === 'number') params[key] = value;
  }

  return params;
}

/** Відмова сервера про одну колонку запиту; інша відмова (таблиця, вікно, право) — `null`. */
export function columnConflictOf(error: unknown, columns: readonly BindingMonthColumn[]): MonthConflict | null {
  if (!(error instanceof EcrApiError)) return null;

  const messageKey = error.problem.extensions2?.['messageKey'];
  const code = error.problem.extensions2?.['column'];
  if (typeof messageKey !== 'string' || !ColumnConflictKeys.includes(messageKey) || typeof code !== 'string') return null;

  const column = columns.find((c) => c.code === code);
  if (column === undefined) return null;

  return { columnDefId: column.id, messageKey, text: conflictText(messageKey, paramsOf(error)) ?? messageKey };
}

/** Підсумок перевірки рядка: які місяці пройдуть, які відмовлено й чому. */
export interface RowCheck {
  /** Колонки, що пройшли пробний запуск. */
  readonly ok: readonly BindingMonthColumn[];
  readonly conflicts: ReadonlyMap<number, MonthConflict>;
  /** Відповідь пробного запуску на колонки `ok`; `null` — жодна не пройшла. */
  readonly result: CreateCellBindingsResult | null;
  /** Відмова не про колонку (таблиця Q-17, вікно, рядок, право) — показати як помилку. */
  readonly error: unknown;
}

/**
 * Пробний запуск рядка з розкладкою відмов по місяцях.
 *
 * ⚠ Сервер на `dryRun` зупиняється на ПЕРШІЙ відмові. Тож відмову про колонку записано її місяцю, а запит
 * повторено без неї — не більше, ніж колонок у запиті (≤ 12), і лише доки відмови стосуються колонок.
 */
export async function checkRow(
  base: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'>,
  columns: readonly BindingMonthColumn[],
  known: ReadonlyMap<number, MonthConflict>,
): Promise<RowCheck> {
  const conflicts = new Map(known);
  let remaining = columns.filter((c) => !conflicts.has(c.id));

  while (remaining.length > 0) {
    try {
      const result = await createCellBindings({ ...base, columnDefIds: remaining.map((c) => c.id), dryRun: true });

      return { ok: remaining, conflicts, result, error: null };
    } catch (error) {
      const found = columnConflictOf(error, remaining);
      if (found === null) return { ok: [], conflicts, result: null, error };

      conflicts.set(found.columnDefId, found);
      remaining = remaining.filter((c) => c.id !== found.columnDefId);
    }
  }

  return { ok: [], conflicts, result: null, error: null };
}

/** Запит прив'язки рядка — колонки, що пройшли перевірку, без `dryRun`. */
export function createRequestOf(
  base: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'>,
  ok: readonly BindingMonthColumn[],
): CreateCellBindingsRequest {
  return { ...base, columnDefIds: ok.map((c) => c.id), dryRun: false };
}
