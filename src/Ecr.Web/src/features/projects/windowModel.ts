import type { components } from '@/api/schema';
import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';
import { addDays, siteDateOf, utcMidnight } from './policyPreviewDates';

/*
 * ✎ project-window (stage 2, §5.3 of the plan): pure rules for showing the project window and the template rule in the project — without components,
 * so each is checked by a unit test. Numbers and states are computed by the SERVER (`windowEndsAtUtc`, `templateWindowEndsAtUtc`,
 * impact preview); here only translation into site dates, labels and the rule request body.
 */

type Schemas = components['schemas'];

export type RuleKind = Schemas['ProjectTemplateRuleKind'];
export type TemplateRuleRequest = Schemas['SetProjectTemplateRuleRequest'];

/** The part of a project template row that concerns the rule. */
export type TemplateRuleRow = Pick<
  Schemas['ProjectTemplateDto'],
  'ruleKind' | 'periodPolicyId' | 'windowOffsetDays' | 'yearEndAutoReopen' | 'yearEditWindow'
>;

/** Rule kinds in display order. */
export const RuleKinds: readonly RuleKind[] = ['Inherit', 'Monthly', 'WholeWindowYearData', 'WholeWindowAll'];

/**
 * Rule kind of a row. ⚠ An older server does not return the `ruleKind` field — then the old template flag "year window"
 * (`yearEditWindow`) applies, and only in a monthly project (`YearEditWindowFacts.Decide`).
 */
export function ruleKindOf(row: Pick<TemplateRuleRow, 'ruleKind' | 'yearEditWindow'>, monthlyProject: boolean = true): RuleKind {
  if (row.ruleKind !== undefined) return row.ruleKind;
  return row.yearEditWindow && monthlyProject ? 'WholeWindowYearData' : 'Inherit';
}

/** Rule kind name. ⚠ Keys are literals: the key guard must see each one that reaches `t()`. */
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

/** Explanation of the rule kind — under the select field and in the calendar lane note. */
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

/** Short rule label of a row: "Monthly · STD"; policy unknown — only the kind. */
export function ruleLabel(row: TemplateRuleRow, policyCode: string | undefined, monthlyProject: boolean = true): string {
  const kind = ruleKindOf(row, monthlyProject);
  return kind === 'Monthly' && policyCode !== undefined
    ? t('projects.rule.labelMonthly', { policy: policyCode })
    : ruleKindText(kind);
}

/**
 * Last day of the window INCLUSIVE as a site date (`yyyy-MM-dd`) from the server's exclusive boundary (`…EndsAtUtc` — midnight
 * of the next day in the site zone). `null` — there is no boundary or it is unreadable.
 */
export function windowLastDay(endsAtUtc: string | null | undefined, timeZoneId: string): string | null {
  if (endsAtUtc === null || endsAtUtc === undefined) return null;
  const at = Date.parse(endsAtUtc);
  if (Number.isNaN(at)) return null;

  return siteDateOf(new Date(at - 1).toISOString(), timeZoneId);
}

/**
 * Project year from the period calendar: first and last day (`yyyy-MM-dd`). ⚠ The calendar does not return the period start — the same
 * derivation as in the policy calendar: start of the first period = its opening minus the project policy's opening offset.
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
  // An incomplete period row (older server) — we do not show the year rather than crash.
  if (typeof last.periodEnd !== 'string' || typeof first.startsAt !== 'string') return null;

  const opened = siteDateOf(first.startsAt, calendar.timeZoneId);
  if (opened === null) return null;

  return { from: addDays(opened, -calendar.policy.openOffsetDays), to: last.periodEnd.slice(0, 10) };
}

/** A `yyyy-MM-dd` date as that very date (without the browser zone): "14 Feb 2027". */
export function dayText(isoDate: string): string {
  const at = utcMidnight(isoDate);
  return at === null ? isoDate : formatDate(at, { dateStyle: 'medium', timeZone: 'UTC' });
}

/** Rule draft in the editor. */
export interface RuleDraft {
  readonly kind: RuleKind;
  /** Offset set of the monthly rule (policy id) or `null` — not chosen. */
  readonly periodPolicyId: number | null;
  /** `true` — the template's own window offset; `false` — "as in the project". */
  readonly ownWindow: boolean;
  /** Own offset; an empty field — `null`. */
  readonly windowOffsetDays: number | null;
  /** Auto-return after the year end: `null` — "as in the system". */
  readonly yearEndAutoReopen: boolean | null;
}

/** Stored row rule as a draft; with no own offset the project number goes into the field. */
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

/** What is wrong with the draft — or `null` if it can be saved. The server performs the same checks. */
export function ruleProblem(draft: RuleDraft, projectOffsetDays: number): 'policy' | 'window' | null {
  if (draft.kind === 'Monthly' && draft.periodPolicyId === null) return 'policy';
  if (draft.ownWindow) {
    const days = draft.windowOffsetDays;
    if (days === null || !Number.isInteger(days) || days < 0 || days > projectOffsetDays) return 'window';
  }

  return null;
}

/**
 * Body of `PUT …/templates/{id}/rule`. The offset set — only for a monthly rule (the server forbids it for the rest); the auto-return
 * switch applies only to a monthly rule, so `null` is sent for the rest.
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

/** Whether the draft gives the same rule as the one already stored (then "Save" has nothing to do). */
export function sameRule(a: TemplateRuleRequest, b: TemplateRuleRequest): boolean {
  return (
    a.ruleKind === b.ruleKind &&
    a.periodPolicyId === b.periodPolicyId &&
    a.windowOffsetDays === b.windowOffsetDays &&
    a.yearEndAutoReopen === b.yearEndAutoReopen
  );
}
