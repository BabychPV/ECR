import type { components } from '@/api/schema';

type PeriodState = components['schemas']['PeriodState'];
type ProjectStatus = components['schemas']['ProjectStatus'];

/**
 * Чому документ за цей період не редагується — одна причина, найважливіша
 * (`F-18`).
 *
 * ⛔ Живцем на стенді: у закритому періоді й в архівному проєкті екран не
 * казав нічого — банера не було, «Submit», «Import» і «Recalculate» стояли
 * активні, а сервер на кожну відмовляв. Комірки сіріли без пояснення, а
 * банера поданого аркуша (посібник, розділ 5.3) не з'являлося зовсім.
 *
 * ⚠ Порядок — від ширшого до вужчого: архівний проєкт закриває все, закритий
 * (чи ще не відкритий) період — усі аркуші періоду, стан аркуша — лише його.
 * Показується одна причина: друга під першою нічого б не додала — редагувати
 * однаково не можна.
 */
export type DocumentLock = 'projectArchived' | 'periodClosed' | 'periodNotOpen' | 'sheetSubmitted' | 'sheetApproved' | 'periodClosedAdmin';

/** Що відомо про документ для рішення. `undefined` — ще не прочитано. */
interface DocumentLockFacts {
  /** Рядком із картки документа (projectStatus, PSS-19a); null/undefined — невідомо. */
  readonly projectStatus: ProjectStatus | string | null | undefined;
  readonly periodState: PeriodState | undefined;
  readonly sheetState: string;
  /**
   * ✎ P-1130-ADMIN-ALL (AC-45): рішення картки (`administersAll`) — закритий період цю людину не спиняє (сервер пише слід);
   * `periodClosedAdmin` — лише довідка, дій не замикає.
   */
  readonly administersAll?: boolean | null | undefined;
}

export function documentLockOf(facts: DocumentLockFacts): DocumentLock | null {
  if (facts.projectStatus === 'Archived') return 'projectArchived';
  if (facts.periodState === 'Closed' && facts.administersAll !== true) return 'periodClosed';
  if (facts.periodState === 'Scheduled') return 'periodNotOpen';
  if (facts.sheetState === 'Submitted') return 'sheetSubmitted';
  if (facts.sheetState === 'Approved') return 'sheetApproved';

  return facts.periodState === 'Closed' ? 'periodClosedAdmin' : null;
}

/**
 * Чи причина закриває ДІЇ зі зміни даних — подання, імпорт, перерахунок.
 *
 * ⚠ Стан аркуша сюди не входить: його дії вже вирішує таблиця переходів
 * (`transitions.ts`) — поданий аркуш і так не показує «Submit», а показує
 * «Approve»/«Return for edits», які закривати не можна.
 */
export function locksDataActions(lock: DocumentLock | null): boolean {
  return lock === 'projectArchived' || lock === 'periodClosed' || lock === 'periodNotOpen';
}

/**
 * AN-39 (L8-12, L8-13): чи є серед аркушів документа за період поданий або затверджений -
 * сервер тоді відмовляє в перерахунку документа й у правці його шапки.
 */
export function hasLockedSheet(sheetStates: Readonly<Record<string, string>> | undefined): boolean {
  return Object.values(sheetStates ?? {}).some((state) => state === 'Submitted' || state === 'Approved');
}

/**
 * RC15-C → ✎ DOCUX L1 (BUG-1): чи ЗАТВЕРДЖЕНІ всі аркуші документа — лише тоді сервер не має що рахувати
 * (UAT-recalc-ux 07.11: поданий аркуш перераховується, пропускається лише затверджений).
 */
export function allSheetsApproved(sheetStates: Readonly<Record<string, string>> | undefined): boolean {
  const states = Object.values(sheetStates ?? {});
  return states.length > 0 && states.every((state) => state === 'Approved');
}
