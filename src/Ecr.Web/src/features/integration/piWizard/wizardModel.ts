import type { components } from '@/api/schema';
import type { CatalogKind } from '@/features/mapping/piafCatalogApi';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import type { PiColumnRole } from '../piObjectsApi';
import type { SetSourceEntityColumnsBody } from '../sourceEntityApi';

/*
 * Майстер «Add PI data» (integ-pi-source-wizard, ланка 6; макет 11.12, екрани 2–5). Чиста модель: вибір об'єкта PI,
 * колонки з ролями, куди писати, розклад. Інваріанти колонок — ті самі, що в `SourceEntity.ConfigureColumns` на сервері:
 * людина бачить проблему до «Create», а не `422` після.
 */

/** Спосіб читання (`SourceReadMethod`). */
export type ReadMethod = Exclude<components['schemas']['SourceReadMethod'], null>;
/** Роль колонки без «не читати» (не обрана колонка просто не зберігається). */
export type ColumnRole = Exclude<PiColumnRole, null>;
export type SourceEntityKind = components['schemas']['SourceEntityKind'];

/** Ролі в порядку показу у виборі. */
export const ColumnRoles: readonly ColumnRole[] = ['Key', 'Start', 'End', 'ChangedAt', 'Dimension', 'Value', 'Text'];

/** Що обрано на кроці 1: вʼюха RTQP, шаблон AF чи власний запит. */
export interface PickedObject {
  readonly method: ReadMethod;
  /** Вид сутності, яка буде заведена. */
  readonly kind: SourceEntityKind;
  /** Код сутності: ім'я вʼюхи чи шаблону, для запиту — назва, яку дала людина. */
  readonly code: string;
  readonly displayName: string | null;
  /** Шлях каталогу (може бути навігаційним `?…` — у сутність не йде). */
  readonly path: string | null;
  /** Текст власного запиту (лише `Sql`). */
  readonly sql: string | null;
  /**
   * ✎ all1217-pi-data-flow: що саме людина обрала в дереві AF під шаблоном — елемент і/чи атрибут. Атрибут не ходить сам
   * (Q2 людини): заводиться ШАБЛОН, а обраний атрибут позначається на кроці 2; елемент — фокус перевірки на реальних
   * значеннях. Немає — обрано сам шаблон.
   */
  readonly focus?: PickedFocus | undefined;
}

/** Фокус вибору в дереві AF. */
export interface PickedFocus {
  /** `ID` елемента AF (`null` — обрано атрибут шаблону без елемента). */
  readonly elementId: string | null;
  readonly elementName: string | null;
  /** Атрибут (`null` — обрано елемент). */
  readonly attribute: string | null;
  /** Тип значення атрибута з каталогу (для ролі за замовчуванням). */
  readonly dataType: string | null;
}

/** Ланцюг власників обраного: `шаблон › елемент › атрибут`. */
export function chainOf(picked: Pick<PickedObject, 'code' | 'focus'>): string {
  return [picked.code, picked.focus?.elementName ?? null, picked.focus?.attribute ?? null]
    .filter((part): part is string => part !== null && part.length > 0)
    .join(' › ');
}

/** Вид обраного для бейджа: атрибут / елемент / сам об'єкт. */
export function focusKind(picked: Pick<PickedObject, 'kind' | 'focus'>): CatalogKind {
  const focus = picked.focus;
  if (focus === undefined) return picked.kind;
  if (focus.attribute !== null) {
    if (picked.kind === 'EventTemplate') return 'EventTemplateAttribute';

    return focus.elementId === null ? 'TemplateAttribute' : 'Attribute';
  }
  if (focus.elementId !== null) return 'Element';

  return picked.kind;
}

/**
 * Колонки кроку 2 з фокусом: обраний у дереві атрибут уже позначено (роль — за типом), решта — як підказав сервер.
 */
export function withFocus<T extends { readonly name: string; readonly dataType: string | null; readonly suggestedRole: PiColumnRole }>(
  columns: readonly T[],
  focus: PickedFocus | undefined,
): T[] {
  const attribute = focus?.attribute ?? null;
  if (attribute === null) return [...columns];

  return columns.map((column) =>
    column.name.toLowerCase() === attribute.toLowerCase() && column.suggestedRole === null
      ? { ...column, suggestedRole: fallbackRole(column.dataType ?? focus?.dataType ?? null) }
      : column,
  );
}

/** Колонка на кроці 2. */
export interface WizardColumn {
  readonly name: string;
  readonly dataType: string | null;
  /** Приклад значення з PI (перший непорожній рядок перегляду); `null` — немає. */
  readonly example: string | null;
  readonly selected: boolean;
  readonly role: ColumnRole;
  readonly ecrName: string;
}

/** Куди писати (крок 3): A — зовнішній розрахунок, B — довідник, C — комірки документа. */
export type Destination = 'Calc' | 'Registry' | 'Cells';

/** Частота читання (крок 4). */
export type ReadEvery = 'Hourly' | 'Daily' | 'Manual';

/** Cron Quartz за частотою; `null` — лише вручну (розклад не заводиться). */
export function cronOf(every: ReadEvery): string | null {
  switch (every) {
    case 'Hourly':
      return '0 0 * * * ?';
    case 'Daily':
      return '0 0 6 * * ?';
    case 'Manual':
      return null;
  }
}

/** Вікно збору назад (днів) від дати «завантажити історію з»; межі сервера — 1…366. */
export function lookbackDaysFrom(fromIso: string | null, now: Date = new Date()): number | null {
  if (fromIso === null || fromIso.length === 0) return null;
  const from = new Date(`${fromIso}T00:00:00Z`);
  if (Number.isNaN(from.getTime())) return null;
  const days = Math.ceil((now.getTime() - from.getTime()) / 86_400_000);

  return Math.min(MaxLookbackDays, Math.max(1, days));
}

/** Стеля глибини розкладу на сервері (`lookbackDays` 1–366). */
export const MaxLookbackDays = 366;

/** «Історія з» глибша за стелю розкладу: розклад читатиме лише останні 366 днів — це показується, не мовчки. */
export function lookbackCapped(fromIso: string | null, now: Date = new Date()): boolean {
  if (fromIso === null || fromIso.length === 0) return false;
  const from = new Date(`${fromIso}T00:00:00Z`);
  if (Number.isNaN(from.getTime())) return false;

  return Math.ceil((now.getTime() - from.getTime()) / 86_400_000) > MaxLookbackDays;
}

/** Вид сутності для обраної позиції каталогу. */
export function entityKindOf(kind: CatalogKind): SourceEntityKind | null {
  switch (kind) {
    case 'TemplateView':
    case 'EventTemplate':
    case 'ElementTemplate':
      return kind;
    default:
      return null;
  }
}

/** Спосіб читання для виду позиції каталогу. */
export function methodOf(kind: SourceEntityKind): ReadMethod {
  return kind === 'TemplateView' ? 'View' : 'Template';
}

/** Чи вид сутності — події (потрібна роль Start; місяць події — за Start, рішення людини 11.12). */
export function needsStart(picked: Pick<PickedObject, 'method' | 'kind'>): boolean {
  return picked.method === 'View' || picked.method === 'Sql' || picked.kind === 'EventTemplate';
}

const NumericType = /int|decimal|numeric|float|double|real|single|money/i;
const DateType = /date|time/i;

/** Роль за замовчуванням для колонки без підказки сервера. */
export function fallbackRole(dataType: string | null): ColumnRole {
  if (dataType !== null && NumericType.test(dataType)) return 'Value';

  return 'Text';
}

/**
 * Назва в ECR за іменем колонки: латиниця, цифри й `_`; пробіли й інше — прибрано. Порожня — `Column`.
 * ⚠ Сервер приймає 1…128 символів без керівних; ці правила — щоб назва годилась як ім'я поля потоку.
 */
export function ecrNameOf(name: string): string {
  const cleaned = name.replace(/[^\p{L}\p{N}_]+/gu, '');

  return (cleaned.length > 0 ? cleaned : 'Column').slice(0, 128);
}

/** Початкові колонки: обрано ті, для яких сервер підказав роль (ID → Key, StartTime → Start, Modified → ChangedAt). */
export function initialColumns(
  source: readonly { readonly name: string; readonly dataType: string | null; readonly suggestedRole: PiColumnRole }[],
  examples: ReadonlyMap<string, string | null>,
): WizardColumn[] {
  const used = new Set<string>();

  return source.map((column) => {
    let ecrName = ecrNameOf(column.name);
    for (let n = 2; used.has(ecrName.toLowerCase()); n++) ecrName = `${ecrNameOf(column.name)}${String(n)}`;
    used.add(ecrName.toLowerCase());

    return {
      name: column.name,
      dataType: column.dataType,
      example: examples.get(column.name) ?? null,
      selected: column.suggestedRole !== null,
      role: column.suggestedRole ?? fallbackRole(column.dataType),
      ecrName,
    };
  });
}

/** Проблема набору колонок: ключ рядка і (за потреби) колонка. */
export interface ColumnProblem {
  readonly key:
    | 'piWizard.problem.none'
    | 'piWizard.problem.key'
    | 'piWizard.problem.single'
    | 'piWizard.problem.start'
    | 'piWizard.problem.duplicate'
    | 'piWizard.problem.name'
    | 'piWizard.problem.changedAtType';
  readonly column: string | null;
}

/** Ті самі інваріанти, що на сервері (`SourceEntity.ConfigureColumns`); порожній перелік — можна далі. */
export function columnProblems(picked: Pick<PickedObject, 'method' | 'kind'>, columns: readonly WizardColumn[]): ColumnProblem[] {
  const chosen = columns.filter((column) => column.selected);
  if (chosen.length === 0) return [{ key: 'piWizard.problem.none', column: null }];

  const problems: ColumnProblem[] = [];
  const names = new Set<string>();
  for (const column of chosen) {
    const ecr = column.ecrName.trim();
    if (ecr.length === 0 || ecr.length > 128 || /\p{Cc}/u.test(ecr)) {
      problems.push({ key: 'piWizard.problem.name', column: column.name });
    } else if (names.has(ecr.toLowerCase())) {
      problems.push({ key: 'piWizard.problem.duplicate', column: ecr });
    }
    names.add(ecr.toLowerCase());
    if (hasRole(column, 'ChangedAt') && column.dataType !== null && !DateType.test(column.dataType)) {
      problems.push({ key: 'piWizard.problem.changedAtType', column: column.name });
    }
  }

  if (chosen.filter((column) => hasRole(column, 'Key')).length !== 1) problems.push({ key: 'piWizard.problem.key', column: null });
  for (const role of ['Start', 'End', 'ChangedAt'] as const) {
    if (chosen.filter((column) => column.role === role).length > 1) {
      problems.push({ key: 'piWizard.problem.single', column: role });
      break;
    }
  }
  if (needsStart(picked) && !chosen.some((column) => hasRole(column, 'Start'))) {
    problems.push({ key: 'piWizard.problem.start', column: null });
  }

  return problems;
}

/** Текст проблеми (кожен `t()` — літералом: сторож ключів бачить їх у тексті). */
export function problemText(problem: ColumnProblem): string {
  const column = problem.column ?? '';
  switch (problem.key) {
    case 'piWizard.problem.none':
      return t('piWizard.problem.none');
    case 'piWizard.problem.key':
      return t('piWizard.problem.key');
    case 'piWizard.problem.single':
      return t('piWizard.problem.single', { role: roleLabel(column as ColumnRole) });
    case 'piWizard.problem.start':
      return t('piWizard.problem.start');
    case 'piWizard.problem.duplicate':
      return t('piWizard.problem.duplicate', { name: column });
    case 'piWizard.problem.name':
      return t('piWizard.problem.name', { column });
    case 'piWizard.problem.changedAtType':
      return t('piWizard.problem.changedAtType', { column });
  }
}

/** Тіло `PUT sources/{id}/columns`. */
export function columnsBody(picked: PickedObject, columns: readonly WizardColumn[]): SetSourceEntityColumnsBody {
  return {
    readMethod: picked.method,
    sql: picked.method === 'Sql' ? picked.sql : null,
    columns: columns
      .filter((column) => column.selected)
      .map((column) => ({
        columnName: column.name,
        role: column.role,
        ecrName: column.ecrName.trim(),
        dataType: column.dataType,
      })),
  };
}

/** Колонка з роллю (перша), або `null`. */
/**
 * Роль КОЛОНКИ джерела (Key, Start, Value…) — не роль користувача: рішення про доступ клієнт не приймає (ФВ-14.10).
 */
export function hasRole(column: Pick<WizardColumn, 'role'>, role: ColumnRole): boolean {
  return column.role === role;
}

export function columnWithRole(columns: readonly WizardColumn[], role: ColumnRole): WizardColumn | null {
  return columns.find((column) => column.selected && column.role === role) ?? null;
}

/** Підпис ролі (`t()` літералами). */
export function roleLabel(role: ColumnRole): string {
  switch (role) {
    case 'Key':
      return t('piWizard.role.Key');
    case 'Start':
      return t('piWizard.role.Start');
    case 'End':
      return t('piWizard.role.End');
    case 'ChangedAt':
      return t('piWizard.role.ChangedAt');
    case 'Dimension':
      return t('piWizard.role.Dimension');
    case 'Value':
      return t('piWizard.role.Value');
    case 'Text':
      return t('piWizard.role.Text');
  }
}

const IsoDateTime = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;

/** Значення клітинки перегляду для людини: дата — локально, `null` — тире, довгий GUID — скорочено з повним у підказці. */
export function cellText(value: unknown): string {
  if (value === null || value === undefined) return '—';
  if (typeof value === 'string') {
    if (IsoDateTime.test(value)) {
      const date = new Date(value);
      if (!Number.isNaN(date.getTime())) return formatDateTime(date, { dateStyle: 'short', timeStyle: 'medium' });
    }

    return value;
  }
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);

  return JSON.stringify(value);
}

/** Приклади значень: перший непорожній у кожній колонці перегляду. */
export function examplesOf(
  columns: readonly { readonly name: string }[],
  rows: readonly (readonly unknown[])[],
): Map<string, string | null> {
  const result = new Map<string, string | null>();
  columns.forEach((column, index) => {
    const row = rows.find((candidate) => candidate[index] !== null && candidate[index] !== undefined && candidate[index] !== '');
    result.set(column.name, row === undefined ? null : cellText(row[index]));
  });

  return result;
}
