import type { components } from '@/api/schema';
import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';
import { addDays, siteDateOf, utcMidnight } from './policyPreviewDates';

/*
 * ✎ project-window (етап 2, §5.3 плану): чисті правила показу вікна проєкту й правила шаблону в проєкті — без компонентів,
 * щоб кожне перевірялося модульним тестом. Числа й стани рахує СЕРВЕР (`windowEndsAtUtc`, `templateWindowEndsAtUtc`,
 * перегляд наслідків); тут — лише переклад у дати майданчика, підписи й тіло запиту правила.
 */

type Schemas = components['schemas'];

export type RuleKind = Schemas['ProjectTemplateRuleKind'];
export type TemplateRuleRequest = Schemas['SetProjectTemplateRuleRequest'];

/** Те з рядка шаблону проєкту, що стосується правила. */
export type TemplateRuleRow = Pick<
  Schemas['ProjectTemplateDto'],
  'ruleKind' | 'periodPolicyId' | 'windowOffsetDays' | 'yearEndAutoReopen' | 'yearEditWindow'
>;

/** Види правила в порядку показу. */
export const RuleKinds: readonly RuleKind[] = ['Inherit', 'Monthly', 'WholeWindowYearData', 'WholeWindowAll'];

/**
 * Вид правила рядка. ⚠ Старіший сервер поля `ruleKind` не віддає — тоді діє давній прапорець шаблону «річне вікно»
 * (`yearEditWindow`), і лише в місячному проєкті (`YearEditWindowFacts.Decide`).
 */
export function ruleKindOf(row: Pick<TemplateRuleRow, 'ruleKind' | 'yearEditWindow'>, monthlyProject: boolean = true): RuleKind {
  if (row.ruleKind !== undefined) return row.ruleKind;
  return row.yearEditWindow && monthlyProject ? 'WholeWindowYearData' : 'Inherit';
}

/** Назва виду правила. ⚠ Ключі — літералами: сторож ключів має бачити кожен, що доходить до `t()`. */
export function ruleKindText(kind: RuleKind): string {
  switch (kind) {
    case 'Monthly':
      return t('projects.rule.kind.monthly');
    case 'WholeWindowYearData':
      return t('projects.rule.kind.wholeYearData');
    case 'WholeWindowAll':
      return t('projects.rule.kind.wholeAll');
    default:
      return t('projects.rule.kind.inherit');
  }
}

/** Пояснення виду правила — під полем вибору й у примітці доріжки календаря. */
export function ruleKindHint(kind: RuleKind): string {
  switch (kind) {
    case 'Monthly':
      return t('projects.rule.hint.monthly');
    case 'WholeWindowYearData':
      return t('projects.rule.hint.wholeYearData');
    case 'WholeWindowAll':
      return t('projects.rule.hint.wholeAll');
    default:
      return t('projects.rule.hint.inherit');
  }
}

/** Короткий підпис правила рядка: «Monthly · STD»; політика невідома — лише вид. */
export function ruleLabel(row: TemplateRuleRow, policyCode: string | undefined, monthlyProject: boolean = true): string {
  const kind = ruleKindOf(row, monthlyProject);
  return kind === 'Monthly' && policyCode !== undefined
    ? t('projects.rule.labelMonthly', { policy: policyCode })
    : ruleKindText(kind);
}

/**
 * Останній день вікна ВКЛЮЧНО як дата майданчика (`yyyy-MM-dd`) з виключної межі сервера (`…EndsAtUtc` — опівніч
 * наступного дня в поясі майданчика). `null` — межі немає або вона не читається.
 */
export function windowLastDay(endsAtUtc: string | null | undefined, timeZoneId: string): string | null {
  if (endsAtUtc === null || endsAtUtc === undefined) return null;
  const at = Date.parse(endsAtUtc);
  if (Number.isNaN(at)) return null;

  return siteDateOf(new Date(at - 1).toISOString(), timeZoneId);
}

/**
 * Рік проєкту з календаря періодів: перший і останній день (`yyyy-MM-dd`). ⚠ Початку періоду календар не віддає — той
 * самий вивід, що в календарі політик: початок першого періоду = його відкриття мінус зсув відкриття політики проєкту.
 */
export function projectYearRange(
  calendar:
    | {
        readonly timeZoneId: string;
        readonly policy: { readonly openOffsetDays: number };
        readonly periods: readonly { readonly periodKey: number; readonly startsAt: string; readonly periodEnd: string }[];
      }
    | undefined,
): { readonly from: string; readonly to: string } | null {
  const sorted = [...(calendar?.periods ?? [])].sort((a, b) => a.periodKey - b.periodKey);
  const first = sorted[0];
  const last = sorted.at(-1);
  if (calendar === undefined || first === undefined || last === undefined) return null;
  // Неповний рядок періоду (старіший сервер) — року не показуємо, а не падаємо.
  if (typeof last.periodEnd !== 'string' || typeof first.startsAt !== 'string') return null;

  const opened = siteDateOf(first.startsAt, calendar.timeZoneId);
  if (opened === null) return null;

  return { from: addDays(opened, -calendar.policy.openOffsetDays), to: last.periodEnd.slice(0, 10) };
}

/** Дата `yyyy-MM-dd` як сама ця дата (без поясу браузера): «14 Feb 2027». */
export function dayText(isoDate: string): string {
  const at = utcMidnight(isoDate);
  return at === null ? isoDate : formatDate(at, { dateStyle: 'medium', timeZone: 'UTC' });
}

/** Чернетка правила в редакторі. */
export interface RuleDraft {
  readonly kind: RuleKind;
  /** Набір зсувів помісячного правила (id політики) або `null` — не обрано. */
  readonly periodPolicyId: number | null;
  /** `true` — власне зміщення вікна шаблону; `false` — «як у проєкті». */
  readonly ownWindow: boolean;
  /** Власне зміщення; порожнє поле — `null`. */
  readonly windowOffsetDays: number | null;
  /** Автоповернення після кінця року: `null` — «як у системі». */
  readonly yearEndAutoReopen: boolean | null;
}

/** Збережене правило рядка як чернетка; власного зміщення немає — у полі проєктне число. */
export function ruleDraftOf(row: TemplateRuleRow, projectOffsetDays: number, monthlyProject: boolean = true): RuleDraft {
  const own = row.windowOffsetDays ?? null;
  return {
    kind: ruleKindOf(row, monthlyProject),
    periodPolicyId: row.periodPolicyId ?? null,
    ownWindow: own !== null,
    windowOffsetDays: own ?? projectOffsetDays,
    yearEndAutoReopen: row.yearEndAutoReopen ?? null,
  };
}

/** Що не так із чернеткою — або `null`, якщо її можна зберігати. Ті самі перевірки робить сервер. */
export function ruleProblem(draft: RuleDraft, projectOffsetDays: number): 'policy' | 'window' | null {
  if (draft.kind === 'Monthly' && draft.periodPolicyId === null) return 'policy';
  if (draft.ownWindow) {
    const days = draft.windowOffsetDays;
    if (days === null || !Number.isInteger(days) || days < 0 || days > projectOffsetDays) return 'window';
  }

  return null;
}

/**
 * Тіло `PUT …/templates/{id}/rule`. Набір зсувів — лише помісячному правилу (решті сервер його забороняє); перемикач
 * автоповернення діє лише на помісячне правило, тому для решти йде `null`.
 */
export function ruleRequest(draft: RuleDraft): TemplateRuleRequest {
  const monthly = draft.kind === 'Monthly';
  return {
    ruleKind: draft.kind,
    periodPolicyId: monthly ? draft.periodPolicyId : null,
    windowOffsetDays: draft.ownWindow ? draft.windowOffsetDays : null,
    yearEndAutoReopen: monthly ? draft.yearEndAutoReopen : null,
  };
}

/** Чи чернетка дає те саме правило, що вже збережене (тоді «Save» нема чого робити). */
export function sameRule(a: TemplateRuleRequest, b: TemplateRuleRequest): boolean {
  return (
    a.ruleKind === b.ruleKind &&
    a.periodPolicyId === b.periodPolicyId &&
    a.windowOffsetDays === b.windowOffsetDays &&
    a.yearEndAutoReopen === b.yearEndAutoReopen
  );
}
