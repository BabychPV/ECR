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

/** Підсумок перевірки рядка: які місяці пройдуть, які відмовлено й чому. */
export interface RowCheck {
  /** Колонки, що пройшли пробний запуск. */
  readonly ok: readonly BindingMonthColumn[];
  readonly conflicts: ReadonlyMap<number, MonthConflict>;
  /** Відповідь пробного запуску (мапінг-якір, межі, підсумок колонок); `null` — запиту не було або відмова не про колонку. */
  readonly result: CreateCellBindingsResult | null;
  /** Відмова не про колонку (таблиця Q-17, вікно, рядок, право) — показати як помилку. */
  readonly error: unknown;
}

/**
 * Пробний запуск рядка з розкладкою відмов по місяцях — ОДИН запит.
 *
 * ✎ D-603 (хвіст A): сервер на `dryRun` перевіряє всі колонки й повертає підсумок кожної (`columns`), тож повторів
 * без відмовленої колонки більше немає. Відомі наперед відмови (`known`: формула, не числова, зайнята) у запит не йдуть.
 */
export async function checkRow(
  base: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'>,
  columns: readonly BindingMonthColumn[],
  known: ReadonlyMap<number, MonthConflict>,
): Promise<RowCheck> {
  const conflicts = new Map(known);
  const remaining = columns.filter((c) => !conflicts.has(c.id));
  if (remaining.length === 0) return { ok: [], conflicts, result: null, error: null };

  let result: CreateCellBindingsResult;
  try {
    result = await createCellBindings({ ...base, columnDefIds: remaining.map((c) => c.id), dryRun: true });
  } catch (error) {
    return { ok: [], conflicts, result: null, error };
  }

  for (const check of result.columns) {
    const column = remaining.find((c) => c.id === check.columnDefId);
    if (check.ok || column === undefined) continue;

    const messageKey = check.messageKey ?? check.errorCode ?? '';
    conflicts.set(column.id, {
      columnDefId: column.id,
      messageKey,
      text: conflictText(messageKey, { ...(check.params ?? {}) }) ?? messageKey,
    });
  }

  return { ok: remaining.filter((c) => !conflicts.has(c.id)), conflicts, result, error: null };
}

/** Запит прив'язки рядка — колонки, що пройшли перевірку, без `dryRun`. */
export function createRequestOf(
  base: Omit<CreateCellBindingsRequest, 'columnDefIds' | 'dryRun'>,
  ok: readonly BindingMonthColumn[],
): CreateCellBindingsRequest {
  return { ...base, columnDefIds: ok.map((c) => c.id), dryRun: false };
}

/**
 * ✎ integ-pi-binding-next AC-2 (tester b88): a row's bindings with the same tag, aggregation and window are one group in the
 * list (12 nearly identical lines per table row read as noise). Order: row, then tag; months inside by number.
 */
export interface BindingGroup {
  readonly key: string;
  readonly rowKey: string;
  readonly bindings: readonly CellBinding[];
}

/** Group key: row, entity and tag, aggregation, series shape, window (all six boundaries). */
export function bindingGroupKey(b: CellBinding): string {
  const w = b.window;
  return [
    b.rowKey,
    b.sourceEntityId,
    b.sourceField,
    b.aggregation,
    b.isStep ? 1 : 0,
    w.kind,
    w.startMonthOffset,
    w.startDay,
    w.startHour,
    w.endMonthOffset,
    w.endDay,
    w.endHour,
  ].join('|');
}

/** Groups the table's bindings (see `BindingGroup`). */
export function groupBindings(list: readonly CellBinding[]): BindingGroup[] {
  const groups = new Map<string, CellBinding[]>();
  for (const b of list) {
    const key = bindingGroupKey(b);
    const group = groups.get(key);
    if (group === undefined) groups.set(key, [b]);
    else group.push(b);
  }

  return [...groups.entries()]
    .map(([key, bindings]) => ({
      key,
      rowKey: bindings[0]!.rowKey,
      bindings: [...bindings].sort((a, b) => (a.monthNumber ?? 0) - (b.monthNumber ?? 0)),
    }))
    .sort(
      (a, b) =>
        a.rowKey.localeCompare(b.rowKey) ||
        a.bindings[0]!.sourceField.localeCompare(b.bindings[0]!.sourceField) ||
        a.key.localeCompare(b.key),
    );
}

/** The group's months in short: continuous ranges "M1–M6", single ones "M9"; without a month number, the column code. */
export function monthsSummary(bindings: readonly CellBinding[]): string {
  const months = bindings
    .map((b) => b.monthNumber)
    .filter((m): m is number => typeof m === 'number')
    .sort((a, b) => a - b);
  const parts: string[] = [];
  let start: number | null = null;
  let prev: number | null = null;
  const flush = (): void => {
    if (start !== null && prev !== null) parts.push(start === prev ? `M${start}` : `M${start}–M${prev}`);
  };
  for (const m of months) {
    if (prev !== null && m === prev + 1) {
      prev = m;
      continue;
    }
    flush();
    start = m;
    prev = m;
  }
  flush();

  return [...parts, ...bindings.filter((b) => typeof b.monthNumber !== 'number').map((b) => b.columnCode)].join(', ');
}
