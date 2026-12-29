import { useMemo, type JSX } from 'react';
import { Group, Text, UnstyledButton } from '@mantine/core';
import { useDocumentListSummary } from '@/features/documents/api';
import { type DocumentStateFilter } from '@/features/documents/documentListApi';
import { periodNameOf, type PeriodName } from '@/features/documents/documentPeriod';
import { useProjectsPeriodName } from '@/features/projects/projectPeriodName';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { FilterInline } from '@/shared/ui/FilterBar';
import { statusKey, statusTone, toneFills, type StatusTone } from '@/shared/ui/StatusBadge';
import type { DocumentListFilters } from './documentListFilters';

interface DocumentListSummaryStripProps {
  /** For which period to summarize; `null` — no period chosen. */
  readonly periodKey: number | null;

  /** ✎ Period clarity: year under "All months" — counters for the year (`GET /documents/summary?year=`). */
  readonly year?: number | null | undefined;

  /**
   * The state filter — the same as in `<DocumentListFilterBar>`.
   *
   * ⛔ The strip holds no "selected" of its own: both it and the filter list read
   * `state` from the ADDRESS (`useDocumentListFilters`), so they have nowhere to diverge.
   */
  readonly filters: Pick<DocumentListFilters, 'state' | 'setState'> & Partial<Pick<DocumentListFilters, 'projectId'>>;
}

/** A strip counter. `state` — the filter value; `null` — the counter does not filter. */
interface Counter {
  readonly id: string;
  readonly label: string;
  readonly count: number;
  readonly tone: StatusTone | null;
  readonly state: DocumentStateFilter | null;
}

/**
 * Strip of counters above the document list (`BE-09`, `BE-09b`).
 *
 * A state counter is a toggle button: a click puts `state` into the address the same way
 * as choosing in the filter, a repeated click on the active one clears it. "With issues" is
 * not a sheet state, there is no server filter for it, so it stays a plain number.
 *
 * ⚠ The active one is marked with `aria-pressed`, a bold and underlined label —
 * the same NON-color channels as in `shared/ui/StatStrip` (`FR-14.18`).
 * `StatStrip` itself is not used: it holds ≤ 4 indicators (`L4`), and here there are up to five.
 *
 * ⚠ The state labels are the same catalog strings as in `<StatusBadge>`
 * (`status.sheet.*`): the number above the table and the badge in it must name the state
 * with the same word.
 *
 * ⚠ The number and label are ON ONE LINE ("1 Draft"), and the strip sits at the END of the row
 * of filters (`<DocumentListFilterBar>{strip}</…>`), centered on the field height —
 * decision of the person 2026-10-06: a number above the label next to the toggles is "not on
 * the same level, looks odd". The `StatStrip` indicator and the
 * mockup (`.stat`: monospace number + small label, `align-items:
 * baseline`) draw it the same way. ⚠ Deviation from the mockup: there the strip is a separate row ABOVE
 * the filters; here — in the same row, as the person asked.
 *
 * ⛔ Without a period, while loading, and on a strip failure there is NO strip at all: zeros
 * in its place would read as "no documents". Without a period it also cannot
 * filter — the state outside a period is undefined (`D-93`), — so the `periodKey`
 * check is here explicitly, not only in the query's `enabled`.
 */
/**
 * ✎ UAT-p3 №3: the caption of the counters scope — year ("Year 2026") or month ("March 2026") and projects (chosen or all
 * visible). The year takes precedence — by the same rule as the `useDocumentListSummary` query.
 */
export function summaryScopeLabel(
  periodKey: number | null,
  year: number | null,
  projectId: number | null,
  periodName: PeriodName = periodNameOf,
): string {
  const period =
    year !== null ? t('documents.summaryScopeYear', { year: String(year) }) : periodName(periodKey ?? 0);
  const projects = projectId === null ? t('documents.summaryScopeAllProjects') : t('documents.summaryScopeOneProject');

  return t('documents.summaryScope', { period, projects });
}

export function DocumentListSummaryStrip({
  periodKey,
  year = null,
  filters,
}: DocumentListSummaryStripProps): JSX.Element | null {
  // ⛔ Y7-02: counters for the same project as the list under the strip.
  // ✎ Period clarity: under "All months" — by year, by the same rule as the state filter by year.
  const projectId = filters.projectId ?? null;
  const summary = useDocumentListSummary(periodKey, undefined, projectId, year);
  const counted = useMemo(() => (projectId === null ? null : [projectId]), [projectId]);
  const periodName = useProjectsPeriodName(counted, periodKey !== null && year === null);

  if ((periodKey === null && year === null) || summary.data === undefined) {
    return null;
  }

  const active = filters.state;

  /*
   * ⛔ Rejected — only when there ARE rejected ones (decision of the person, 2026-09-19). In a
   * calm state the strip holds four numbers without color; "0 rejected"
   * in red would train people not to look at red. The tone is the same one with which
   * `<StatusBadge>` draws `sheet/Rejected`, from the same table, not its own.
   *
   * ⚠ Exception — the `Rejected` filter is already active: then the counter stays (without
   * color if zero), otherwise the active filter would have neither a mark
   * nor a button to clear it on the strip.
   */
  const rejected: readonly Counter[] =
    summary.data.rejected > 0 || active === 'Rejected'
      ? [
          {
            id: 'rejected',
            label: t(statusKey('sheet', 'Rejected')),
            count: summary.data.rejected,
            tone: summary.data.rejected > 0 ? statusTone('sheet', 'Rejected') : null,
            state: 'Rejected',
          },
        ]
      : [];

  /*
   * ✎ UAT-recalc-ux: "partly submitted" — separate from draft (`02-contracts.md`, document approval state). Like
   * Rejected — only when such documents EXIST or the filter is already active: the strip in a calm state does not grow zeros.
   */
  const partlyCount = summary.data.partlySubmitted ?? 0;
  const partly: readonly Counter[] =
    partlyCount > 0 || active === 'PartlySubmitted'
      ? [
          {
            id: 'partlySubmitted',
            label: t('documents.statePartlySubmitted'),
            count: partlyCount,
            tone: null,
            state: 'PartlySubmitted',
          },
        ]
      : [];

  /*
   * ✎ B147 (B75): "no approval" — documents whose template version for the period has no submission and approval; the server does not put them
   * into the five state numbers. Like PartlySubmitted — only when they EXIST or the filter is already active; without color.
   */
  const noApprovalCount = summary.data.noApproval ?? 0;
  const noApproval: readonly Counter[] =
    noApprovalCount > 0 || active === 'NoApproval'
      ? [{ id: 'noApproval', label: t('workflow.noApproval'), count: noApprovalCount, tone: null, state: 'NoApproval' }]
      : [];

  const counters: readonly Counter[] = [
    { id: 'draft', label: t(statusKey('sheet', 'Draft')), count: summary.data.draft, tone: null, state: 'Draft' },
    ...partly,
    {
      id: 'submitted',
      label: t(statusKey('sheet', 'Submitted')),
      count: summary.data.submitted,
      tone: null,
      state: 'Submitted',
    },
    ...rejected,
    { id: 'approved', label: t(statusKey('sheet', 'Approved')), count: summary.data.approved, tone: null, state: 'Approved' },
    ...noApproval,
    { id: 'withIssues', label: t('documents.summaryWithIssues'), count: summary.data.withIssues, tone: null, state: null },
  ];

  return (
    // ✎ F13 fg5 (09.11): on a narrow screen the strip wraps (`documentsList.css`, `.ecr-docs-summary-strip`) —
    // with Partly submitted and Rejected it overflowed by 109 px beyond 375 px.
    <FilterInline
      gap="lg"
      role="group"
      aria-label={t('documents.summaryLabel')}
      data-summary-strip=""
      className="ecr-docs-summary-strip"
    >
      {/* ✎ UAT-p3 №3: for which period and which projects it was counted — otherwise the numbers "contradict" the campaign overview. */}
      <Text span size="xs" c="dimmed" data-summary-scope="">
        {summaryScopeLabel(periodKey, year, projectId, periodName)}
      </Text>
      {counters.map((counter) => {
        const pressed = counter.state !== null && counter.state === active;

        const content = (
          <Group gap="xs" align="baseline" wrap="nowrap">
            <Text
              span
              ff="monospace"
              fw={600}
              // The label alone makes the line: all counters, the scope and the chip beside them keep one baseline.
              lh={0}
              {...(counter.tone === null ? {} : { c: toneFills[counter.tone].text })}
            >
              {formatNumber(counter.count)}
            </Text>
            <Text span size="xs" c="dimmed" {...(pressed ? ({ fw: 700, td: 'underline' } as const) : {})}>
              {counter.label}
            </Text>
          </Group>
        );

        const marks = {
          'data-summary-counter': counter.id,
          'data-summary-tone': counter.tone ?? undefined,
          'data-summary-active': String(pressed),
        };

        return counter.state === null ? (
          // F85: the only counter without a filter counts the numbers of the rows as they are shown; the hint says so.
          <div key={counter.id} {...marks}>
            <Hint label={t('documents.summaryWithIssuesHint')} focusable>
              {content}
            </Hint>
          </div>
        ) : (
          // A real `<button>`: in the tab order, Enter/Space are native.
          <UnstyledButton
            key={counter.id}
            type="button"
            aria-pressed={pressed}
            onClick={() => {
              filters.setState(pressed ? null : counter.state);
            }}
            {...marks}
          >
            {content}
          </UnstyledButton>
        );
      })}
    </FilterInline>
  );
}
