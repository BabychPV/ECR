import type { NotificationRule } from '@/features/notifications/api';

/** Подія матриці правил — рівно перелік сервера. */
type EventKind = NotificationRule['eventKind'];

/** Подія, текст якої живе в каталозі рядків і правиться адміністратором. */
export interface TemplatedEvent {
  readonly eventKind: EventKind;
  /** Ключ теми листа в каталозі. */
  readonly subjectKey: string;
  /** Ключ тіла листа в каталозі. */
  readonly bodyKey: string;
  /** Підстановки, які сервер заповнює в шаблоні цієї події (упорядковані ordinal). */
  readonly placeholders: readonly string[];
  /**
   * ✎ D-451: лист адресний — адресатів рахує сервер із доступу до аркуша (`SheetWorkflowNotifier`), а канал
   * правила дає лише транспорт пошти. `undefined` — адресати каналу (ролі, `D-263`).
   */
  readonly addressed?: 'sheetSubmitted' | 'sheetReturned' | 'sheetApproved';
}

/**
 * Підстановки, які сервер заповнює в шаблонах подій періоду (`PeriodStateJob.NotifyAsync`:
 * `{project}` — код проєкту, `{period}` — ключ і межі періоду). Будь-яка інша лишилася б у листі
 * фігурними дужками.
 */
export const TemplatePlaceholders = ['period', 'project'] as const;

/**
 * ✎ D-451: підстановки листів аркуша (`SheetWorkflowNotifier.Args`): документ, аркуш, період, хто, коли (UTC),
 * посилання на аркуш за період; «повернуто» — ще й причина.
 */
const SheetPlaceholders = ['at', 'by', 'document', 'link', 'period', 'sheet'] as const;
const SheetReturnedPlaceholders = ['at', 'by', 'document', 'link', 'period', 'reason', 'sheet'] as const;

/**
 * Події з власним шаблоном листа (`AN-9`, `PeriodStateJob.NotifyAsync`; ✎ D-451 — листи аркуша,
 * `SheetWorkflowNotifier`).
 *
 * ⛔ Перелік виписаний тут, а не зібраний із `eventKinds` сервера: решта подій (збої задач, збору,
 * експорту, партицій) іде ЗВЕДЕННЯМ збоїв (`NotificationJob`), і окремого шаблону з плейсхолдерами в
 * них немає. Показати для них порожню форму означало б пообіцяти правку, яка нічого не змінить.
 *
 * ⚠ Ключі — ті самі літерали, що передає сервер (`PeriodStateJob.cs`). Зміниться ключ там — цей
 * перелік покаже «шаблону немає в каталозі», а не мовчки правитиме мертвий рядок.
 */
export const TemplatedEvents = [
  {
    eventKind: 'PeriodOpened',
    subjectKey: 'notifications.periodOpened.subject',
    bodyKey: 'notifications.periodOpened.body',
    placeholders: TemplatePlaceholders,
  },
  {
    eventKind: 'PeriodGraceStarted',
    subjectKey: 'notifications.periodGraceStarted.subject',
    bodyKey: 'notifications.periodGraceStarted.body',
    placeholders: TemplatePlaceholders,
  },
  // ✎ D-451: ключі — ті самі літерали, що `SheetWorkflowNotifier` (SubmittedSubjectKey…).
  {
    eventKind: 'SheetSubmitted',
    subjectKey: 'notifications.sheetSubmitted.subject',
    bodyKey: 'notifications.sheetSubmitted.body',
    placeholders: SheetPlaceholders,
    addressed: 'sheetSubmitted',
  },
  {
    eventKind: 'SheetReturned',
    subjectKey: 'notifications.sheetReturned.subject',
    bodyKey: 'notifications.sheetReturned.body',
    placeholders: SheetReturnedPlaceholders,
    addressed: 'sheetReturned',
  },
  // ✎ b50: лист супервізору після остаточного затвердження (`SheetWorkflowNotifier.ApprovedSubjectKey`…).
  {
    eventKind: 'SheetApproved',
    subjectKey: 'notifications.sheetApproved.subject',
    bodyKey: 'notifications.sheetApproved.body',
    placeholders: SheetPlaceholders,
    addressed: 'sheetApproved',
  },
] as const satisfies readonly TemplatedEvent[];

/**
 * Набір плейсхолдерів тексту — без повторів, упорядкований.
 *
 * ⚠ Рівно правило сервера (`UiStringResolver.Placeholders`, шаблон `\{(\w+)\}`, порядок ordinal):
 * інакше клієнт пропустив би те, що сервер відхилить `422`, або навпаки.
 *
 * ⛔ L9-31: `\w` у .NET — ЮНІКОДНИЙ (`[\p{L}\p{Mn}\p{Nd}\p{Pc}]`), у JS — лише `[A-Za-z0-9_]`.
 * Доти `{період}` клієнт плейсхолдером не вважав (ні «невідомий», ні розбіжність набору), а сервер
 * вважав — і відповідав `422`, або лист ішов із фігурними дужками. Тому клас виписано явно з
 * прапорцем `u`. Порядок ordinal — порівняння кодових одиниць UTF-16, як `StringComparer.Ordinal`.
 */
export function placeholdersOf(text: string): string[] {
  const found = new Set<string>();

  for (const match of text.matchAll(/\{([\p{L}\p{Mn}\p{Nd}\p{Pc}]+)\}/gu)) {
    if (match[1] !== undefined) found.add(match[1]);
  }

  return [...found].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
}

/** Чому текст шаблону не можна зберегти; `null` — можна. */
export type TemplateProblem =
  | { readonly kind: 'empty' }
  | { readonly kind: 'unknownPlaceholder'; readonly names: string[] }
  | {
      readonly kind: 'placeholderMismatch';
      readonly expected: string[];
      readonly actual: string[];
    };

/**
 * Перевірка одного поля шаблону до запису.
 *
 * ⛔ Мова за замовчуванням — еталон: порожньою вона бути не може (лист без теми), а
 * плейсхолдери в ній мусять бути з тих, що сервер заповнює. Мова перекладу може бути
 * порожньою — це «зняти переклад», лист піде мовою за замовчуванням; непорожня мусить нести
 * РІВНО набір еталона — те саме правило, яким сервер відповідає `422 placeholderMismatch`.
 *
 * @param value Введений текст.
 * @param reference Текст мовою за замовчуванням.
 * @param isDefault Чи редагується мова за замовчуванням.
 * @param allowed Підстановки події (✎ D-451: у кожної події свій набір; за замовчуванням — події періоду).
 */
export function templateProblem(
  value: string,
  reference: string,
  isDefault: boolean,
  allowed: readonly string[] = TemplatePlaceholders,
): TemplateProblem | null {
  if (value.trim().length === 0) return isDefault ? { kind: 'empty' } : null;

  const actual = placeholdersOf(value);
  const unknown = actual.filter((name) => !allowed.includes(name));
  if (unknown.length > 0) return { kind: 'unknownPlaceholder', names: unknown };

  if (!isDefault) {
    const expected = placeholdersOf(reference);
    if (expected.join(',') !== actual.join(',')) return { kind: 'placeholderMismatch', expected, actual };
  }

  return null;
}
