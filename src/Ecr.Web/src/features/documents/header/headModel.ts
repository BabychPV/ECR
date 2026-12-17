import { lastSubmissionDay } from '@/features/documents/header/deadline';
import type { HeadActions } from './monthStatus';

/**
 * ✎ doc-head-a2 (макет A″, людина 16.12: «так, реалізуй A″»): чисті правила шапки документа. Нових правил процесу тут
 * немає — лише ЩО показати з того, що вже дали сервер (календар періодів, стани місяців, дії моделі `useSheetActions`).
 */

/** Період календаря проєкту — те, що шапці треба для «Due …» і знака місяця в смузі. */
export interface HeadPeriod {
  readonly periodKey: number;
  readonly state: string | null;
  /** Момент переходу Open → Grace (виключна межа вчасного подання; назва поля історична, `PeriodDto`). */
  readonly graceEndsAt: string | null;
  /** Жорстке закриття (виключна межа). */
  readonly endsAt: string | null;
}

/** «Due 20 Dec»: останній день вчасного подання (`yyyy-MM-dd`) і скільки днів лишилось; `urgent` — ≤ 2 дні або прострочено. */
export interface HeadDue {
  readonly day: string;
  readonly daysLeft: number;
  readonly urgent: boolean;
}

const DayMs = 24 * 60 * 60 * 1000;

function dayIndex(isoDay: string): number | null {
  const parts = /^(\d{4})-(\d{2})-(\d{2})$/.exec(isoDay);
  if (parts === null) return null;
  return Date.UTC(Number(parts[1]), Number(parts[2]) - 1, Number(parts[3])) / DayMs;
}

/**
 * Термін місяця для того, хто ще має його подати (чернетка, повернуто). Межа — `graceEndsAt` (з неї правки вже «пізні»),
 * без неї — `endsAt`; обидві виключні, тож останній день — доба перед ними в поясі майданчика (`lastSubmissionDay`).
 * ⛔ Нічого не вигадуємо: немає періоду, межі чи розбору дати — `null` (терміну не показуємо). Закритий місяць чи відкритий
 * для документа (свій строк — у знаку смуги) — теж `null`.
 */
export function dueOf(period: HeadPeriod | undefined, status: string | null, now: Date, reopened = false): HeadDue | null {
  if (period === undefined || reopened) return null;
  if (status !== 'Draft' && status !== 'Rejected' && status !== null) return null;
  if (period.state === 'Closed' || period.state === 'Scheduled') return null;

  const day = lastSubmissionDay(period.graceEndsAt ?? period.endsAt);
  if (day === null) return null;
  const due = dayIndex(day);
  if (due === null) return null;

  const today = Date.UTC(now.getFullYear(), now.getMonth(), now.getDate()) / DayMs;
  const daysLeft = Math.round(due - today);

  return { day, daysLeft, urgent: daysLeft <= 2 };
}

/**
 * Рядок ролі біля стану (вада 7 A′: «Read-only», хоча роль може діяти):
 * - погоджувач на затвердженому з правом повернути — «You can return this month»;
 * - дій над місяцем немає: затверджено — «View only — approved»; подано — «View only — waiting for approver»;
 * - інакше (чернетка, повернуто, є дія) — нічого: стан і кнопки кажуть самі.
 */
export type RoleLine = 'canReturn' | 'viewApproved' | 'viewSubmitted';

export function roleLineOf(status: string | null, actions: HeadActions, workflowOff = false): RoleLine | null {
  if (workflowOff) return null;
  if (status === 'Approved') return actions.reopen ? 'canReturn' : actions.decide || actions.submit ? null : 'viewApproved';
  if (status === 'Submitted' && !actions.decide && !actions.submit && !actions.reopen) return 'viewSubmitted';
  return null;
}

/** «Next waiting ›»: наступний за вибраним місяць, що чекає рішення цієї людини (по колу); немає іншого — `null`. */
export function nextWaitingOf(waiting: readonly number[], selected: number | null): number | null {
  const sorted = [...new Set(waiting)].sort((a, b) => a - b);
  const others = sorted.filter((key) => key !== selected);
  if (others.length === 0) return null;
  if (selected === null) return others[0] ?? null;
  return others.find((key) => key > selected) ?? others[0] ?? null;
}

/** Після «Approve»: місяць, який відкрити далі, — наступний, що чекає (без щойно затвердженого); немає — `null`. */
export function afterApproveOf(waiting: readonly number[], approved: number): number | null {
  return nextWaitingOf(
    waiting.filter((key) => key !== approved),
    approved,
  );
}

/** Знак клітинки смуги (стан не лише кольором, WCAG 1.4.1): той самий набір, що в макеті A″. */
export function stripGlyphOf(cell: string): string {
  switch (cell) {
    case 'approved':
      return '✓';
    case 'submitted':
      return '●';
    case 'returned':
      return '↩';
    case 'late':
      return '!';
    case 'locked':
      return '🔒';
    case 'reopened':
      return '↺';
    default:
      return '';
  }
}
