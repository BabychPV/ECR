import { useState, type CSSProperties, type JSX } from 'react';
import { Button } from '@mantine/core';
import { formatDate } from '@/shared/format';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { policyCalendarPalette } from '@/shared/theme/policyCalendarPalette';
import {
  addDays,
  utcMidnight,
  type PolicyOffsets,
} from './policyPreviewDates';
import {
  Phases,
  axisFor,
  axisFraction,
  currentIndex,
  isFrozen,
  laneDates,
  laneSegments,
  lockedSegments,
  laneSummary,
  projectedPhase,
  visibleRange,
  windowOffsetOf,
  yearWindowRows,
  type Axis,
  type CalendarBasis,
  type LanePeriod,
  type LaneRule,
  type LaneView,
  type Phase,
  type Segment,
  type YearRow,
} from './policyCalendarModel';
import './policyCalendar.css';

/**
 * Calendar lane: a project template (or a generalised sample lane) and its rule.
 *
 * ✎ project-window (stage 2): a template lane shows ITS rule in the project and becomes the place where it is edited
 * (`onEdit` opens the same editor as the Templates tab row).
 */
export interface LaneSpec {
  readonly key: string;
  readonly name: string;
  /** `periodic` — a band per period; `year` — the "whole window" rule: one band of the project year. */
  readonly rule: 'periodic' | 'year';
  /** Rule label (the name of the template rule kind); without it — the generalised lane label. */
  readonly pill?: string | undefined;
  /** Offsets that do NOT follow the editor draft (a policy other than the one being edited); without them — the draft. */
  readonly offsets?: PolicyOffsets | undefined;
  /** The template's own monthly rule: state by dates only, boundaries clipped by the template window. */
  readonly own?: boolean | undefined;
  /** Effective template window offset; without it — the project's. */
  readonly windowOffsetDays?: number | undefined;
  /** Whether the window holds the year's months in late edits after the year end; default — yes. */
  readonly hold?: boolean | undefined;
  /** Explanation of the rule under the bands of an expanded lane. */
  readonly note?: string | undefined;
  /** Open the template rule editor; without it there is no button. */
  readonly onEdit?: (() => void) | undefined;
  /** Accessible name of the edit button ("Edit rule of EMI"). */
  readonly editLabel?: string | undefined;
}

/** How a lane computes state: the template's own rule or the project state, with its own window. */
function ruleOf(lane: LaneSpec, basis: CalendarBasis): LaneRule {
  return {
    own: lane.own === true,
    windowOffsetDays: Math.min(lane.windowOffsetDays ?? windowOffsetOf(basis), windowOffsetOf(basis)),
    hold: lane.hold ?? true,
  };
}

/**
 * Phase colour variables on the calendar root — both sets; CSS picks by theme (`policyCalendar.css`). Values come from the theme,
 * there are no colour literals in the component (FR-14.11).
 */
export function paletteVariables(): CSSProperties {
  const vars: Record<string, string> = {};
  const kebab = (phase: Phase): string => phase.replace(/[A-Z]/gu, (letter) => `-${letter.toLowerCase()}`);
  for (const scheme of ['light', 'dark'] as const) {
    for (const phase of Phases) vars[`--ecr-polcal-${scheme}-${kebab(phase)}`] = policyCalendarPalette[scheme][phase];
  }
  return vars as CSSProperties;
}

/** Phase colour key — the same look as the band segment; hidden from the screen reader (text is always next to it). */
export function PhaseKey({ phase }: { readonly phase: Phase }): JSX.Element {
  return (
    <span className="ecr-polcal-key" aria-hidden="true">
      <span className="ecr-polcal-seg" data-phase={phase} />
    </span>
  );
}

/**
 * Human name of a phase — the same in the legend, totals, `aria-label` of bands and the warning. ⚠ Keys are literals: the
 * `EndpointCoverageTests` guard must see every key that reaches `t()`.
 */
export function phaseText(phase: Phase): string {
  switch (phase) {
    case 'notOpen':
      return t('periods.policyCalendar.phase.notOpen');
    case 'onTime':
      return t('periods.policyCalendar.phase.onTime');
    case 'late':
      return t('periods.policyCalendar.phase.late');
    default:
      return t('periods.policyCalendar.phase.locked');
  }
}

/** Phase legend. */
export function PhaseLegend(): JSX.Element {
  return (
    <ul className="ecr-polcal-legend" aria-label={t('periods.policyCalendar.legend')} data-policy-calendar-legend="">
      {Phases.map((phase) => (
        <li key={phase}>
          <PhaseKey phase={phase} />
          {phaseText(phase)}
        </li>
      ))}
    </ul>
  );
}

/** A `yyyy-MM-dd` date as that very date (without the browser zone): "15 Apr". */
export function shortDate(isoDate: string): string {
  const at = utcMidnight(isoDate);
  return at === null ? isoDate : formatDate(at, { day: 'numeric', month: 'short', timeZone: 'UTC' });
}

/** Full date for the screen reader: "15 Apr 2026". */
export function fullDate(isoDate: string): string {
  const at = utcMidnight(isoDate);
  return at === null ? isoDate : formatDate(at, { dateStyle: 'medium', timeZone: 'UTC' });
}

/** Period label in a band row and in the impact: "February 2026", "Q1 2026". */
export function periodLabel(periodKey: number, kind: CalendarBasis['kind']): string {
  return formatPeriodKey(periodKey, kind);
}

/** Short label in the lane total: month — "Mar", the rest — as `formatPeriodKey`. */
function shortPeriod(periodKey: number, kind: CalendarBasis['kind']): string {
  if (kind !== 'Monthly') return formatPeriodKey(periodKey, kind);
  const year = Math.trunc(periodKey / 100);
  return formatDate(new Date(Date.UTC(year, periodKey - year * 100 - 1, 1)), { month: 'short', timeZone: 'UTC' });
}

/** "next: Oct locks Dec 15" — which phase the period moves into and when. */
function nextText(phase: Phase, params: { readonly period: string; readonly date: string }): string {
  if (phase === 'late') return t('periods.policyCalendar.summary.nextLate', params);
  if (phase === 'locked') return t('periods.policyCalendar.summary.nextLocks', params);
  return t('periods.policyCalendar.summary.nextOpens', params);
}

/** Month grid and the "today" line — the same for the axis and each band. */
function Grid({ axis, today }: { readonly axis: Axis; readonly today: string }): JSX.Element {
  const inside = today >= axis.start && today < axis.end;
  return (
    <>
      {axis.months.map((month) => (
        <span key={month} className="ecr-polcal-month" style={{ insetInlineStart: `${String(axisFraction(axis, month) * 100)}%` }} />
      ))}
      {inside && (
        <span
          className="ecr-polcal-today"
          data-policy-calendar-today=""
          style={{ insetInlineStart: `${String(axisFraction(axis, today) * 100)}%` }}
        />
      )}
    </>
  );
}

function Segments({ axis, segments }: { readonly axis: Axis; readonly segments: readonly Segment[] }): JSX.Element {
  return (
    <>
      {segments.map((segment) => {
        const from = axisFraction(axis, segment.from);
        const to = axisFraction(axis, segment.to);
        return (
          <span
            key={`${segment.phase}-${segment.from}`}
            className="ecr-polcal-seg"
            data-phase={segment.phase}
            style={{ insetInlineStart: `${String(from * 100)}%`, width: `${String(Math.max(0, to - from) * 100)}%` }}
          />
        );
      })}
    </>
  );
}

/** Axis: month labels and "Today, 12 Dec". */
function AxisRow({ axis, today }: { readonly axis: Axis; readonly today: string }): JSX.Element {
  const inside = today >= axis.start && today < axis.end;
  return (
    <div className="ecr-polcal-row ecr-polcal-axis" aria-hidden="true">
      <span />
      <div className="ecr-polcal-track">
        <Grid axis={axis} today={today} />
        {axis.months.map((month, index) => {
          const at = utcMidnight(month);
          if (at === null) return null;
          // Year — on the first month and on every January: the axis crosses a year boundary.
          const withYear = index === 0 || month.endsWith('-01-01');
          return (
            <span
              key={month}
              className="ecr-polcal-month-label"
              style={{ insetInlineStart: `${String(axisFraction(axis, month) * 100)}%` }}
            >
              {formatDate(at, { month: 'short', timeZone: 'UTC' })}
              {/* Year — a separate row above the month: "Jan 27" in one row is wider than the axis step and overlapped its neighbour. */}
              {withYear && <span className="ecr-polcal-year-label">{formatDate(at, { year: '2-digit', timeZone: 'UTC' })}</span>}
            </span>
          );
        })}
        {inside && (
          <span className="ecr-polcal-today-label" style={{ insetInlineStart: `${String(axisFraction(axis, today) * 100)}%` }}>
            {t('periods.policyCalendar.today', { date: shortDate(today) })}
          </span>
        )}
      </div>
    </div>
  );
}

/** Row of a month (quarter, year) of a monthly rule. */
function PeriodRow({
  basis,
  period,
  offsets,
  rule,
  axis,
}: {
  readonly basis: CalendarBasis;
  readonly period: LanePeriod;
  readonly offsets: PolicyOffsets;
  readonly rule: LaneRule;
  readonly axis: Axis;
}): JSX.Element {
  const label = periodLabel(period.periodKey, basis.kind);
  const dates = laneDates(basis, period, offsets, rule);
  const now = phaseText(projectedPhase(basis, period, offsets, rule));

  // ⛔ A locked month is not opened by new offsets (`PeriodStateCatchUp`): the band is solid "locked" from its
  // start, not the draft segments, which would promise "on time" where the server leaves Closed.
  // ✎ project-window: the template's own monthly rule does not read the stored project state — its band is always by dates.
  const lockedForGood = !rule.own && period.state === 'Closed';
  // UAT 12.12: the locked band uses the server's ACTUAL boundaries (when it was on time, late, and from which day locked).
  const segments: Segment[] = lockedForGood ? lockedSegments(period, axis) : laneSegments(basis, period, offsets, rule, axis);

  let aria: string;
  const actual = period.actual ?? null;
  if (lockedForGood && actual !== null) {
    aria = t('periods.policyCalendar.bar.month', {
      period: label,
      opens: fullDate(actual.opensOn),
      late: fullDate(actual.lateFrom),
      locks: fullDate(actual.locksOn),
      state: now,
    });
  } else if (lockedForGood) aria = t('periods.policyCalendar.bar.locked', { period: label });
  else if (period.reopened && isFrozen(basis, period, rule)) aria = t('periods.policyCalendar.bar.reopened', { period: label, state: now });
  else {
    aria = t('periods.policyCalendar.bar.month', {
      period: label,
      opens: fullDate(dates.opensOn),
      late: fullDate(dates.lateFrom),
      locks: fullDate(dates.locksOn),
      state: now,
    });
  }

  return (
    <div className="ecr-polcal-row" data-policy-calendar-period={period.periodKey}>
      <span className="ecr-polcal-row-label" aria-hidden="true">
        {label}
      </span>
      <div className="ecr-polcal-track" role="img" aria-label={aria} data-locked={lockedForGood ? '' : undefined}>
        <Grid axis={axis} today={basis.today} />
        <Segments axis={axis} segments={segments} />
      </div>
    </div>
  );
}

function YearRowView({ row, axis, today }: { readonly row: YearRow; readonly axis: Axis; readonly today: string }): JSX.Element {
  const aria = t('periods.policyCalendar.bar.year', {
    year: String(row.year),
    end: fullDate(row.yearEnd),
    until: fullDate(row.lateUntil),
    state: phaseText(row.phase),
  });
  return (
    <div className="ecr-polcal-row" data-policy-calendar-year={row.year}>
      <span className="ecr-polcal-row-label" aria-hidden="true">
        {row.year}
      </span>
      <div className="ecr-polcal-track" role="img" aria-label={aria}>
        <Grid axis={axis} today={today} />
        <Segments axis={axis} segments={row.segments} />
      </div>
    </div>
  );
}

function monthlySummary(basis: CalendarBasis, offsets: PolicyOffsets, rule: LaneRule): string {
  const summary = laneSummary(basis, offsets, rule);
  const list = (keys: readonly number[]): string => keys.map((key) => shortPeriod(key, basis.kind)).join(', ');
  const parts: string[] = [];
  if (summary.onTime.length > 0) parts.push(t('periods.policyCalendar.summary.onTime', { periods: list(summary.onTime) }));
  if (summary.late.length > 0) parts.push(t('periods.policyCalendar.summary.late', { periods: list(summary.late) }));
  if (parts.length === 0) parts.push(t('periods.policyCalendar.summary.nothingOpen'));
  if (summary.next !== null) {
    parts.push(
      nextText(summary.next.phase, { period: shortPeriod(summary.next.periodKey, basis.kind), date: shortDate(summary.next.on) }),
    );
  }
  return parts.join(' · ');
}

function yearSummary(rows: readonly YearRow[], today: string): string {
  const row = rows.find((candidate) => candidate.year === Number(today.slice(0, 4))) ?? rows.at(-1);
  if (row === undefined) return '';
  const parts: string[] = [];
  if (row.phase === 'onTime') parts.push(t('periods.policyCalendar.summary.yearOpen', { date: shortDate(row.yearEnd) }));
  else if (row.phase === 'late') parts.push(t('periods.policyCalendar.summary.yearLate', { date: shortDate(row.lateUntil) }));
  else parts.push(t('periods.policyCalendar.summary.yearLocked', { date: shortDate(addDays(row.lateUntil, 1)) }));
  if (row.next !== null) parts.push(nextText(row.next.phase, { period: String(row.year), date: shortDate(row.next.on) }));
  return parts.join(' · ');
}

function Lane({
  lane,
  basis,
  offsets: draft,
  axis,
  view,
  onView,
}: {
  readonly lane: LaneSpec;
  readonly basis: CalendarBasis;
  /** Editor draft offsets; a lane with its own `lane.offsets` is drawn by them. */
  readonly offsets: PolicyOffsets;
  readonly axis: Axis;
  readonly view: LaneView;
  readonly onView: (view: LaneView) => void;
}): JSX.Element {
  const expanded = view !== 'collapsed';
  const offsets = lane.offsets ?? draft;
  const rule = ruleOf(lane, basis);
  const rows = lane.rule === 'year' ? yearWindowRows(basis, axis, rule.windowOffsetDays) : [];
  const current = currentIndex(basis);
  const [from, to] = visibleRange(basis.periods.length, current, view);
  const visible = basis.periods.slice(from, to);
  const id = `policy-lane-${lane.key}`;
  let pill: string;
  if (lane.pill !== undefined) pill = lane.pill;
  else if (lane.rule === 'year') pill = t('periods.policyCalendar.lane.pillYear');
  else pill = basis.kind === 'Monthly' ? t('periods.policyCalendar.lane.pillMonthly') : t('periods.policyCalendar.lane.pillPeriodic');
  const note = lane.note ?? (lane.rule === 'year' ? t('projects.rule.note.wholeWindow') : undefined);

  return (
    <section className="ecr-polcal-lane" aria-labelledby={`${id}-name`} data-policy-calendar-lane={lane.rule}>
      <div className="ecr-polcal-lane-head">
        <button
          type="button"
          className="ecr-polcal-lane-toggle"
          aria-expanded={expanded}
          aria-controls={`${id}-rows`}
          onClick={() => onView(expanded ? 'collapsed' : 'around')}
        >
          <span className="ecr-polcal-chevron" aria-hidden="true">
            ›
          </span>
          <span id={`${id}-name`}>{lane.name}</span>
        </button>
        <span className="ecr-polcal-pill" data-policy-calendar-pill={lane.rule}>
          {pill}
        </span>
        {/* ✎ project-window: the template rule is edited here — the same editor as on the Templates tab. */}
        {lane.onEdit !== undefined && (
          <Button
            variant="subtle"
            size="xs"
            aria-label={lane.editLabel}
            onClick={lane.onEdit}
            data-policy-calendar-rule-edit=""
          >
            {t('projects.rule.edit')}
          </Button>
        )}
        <span className="ecr-polcal-summary" data-policy-calendar-summary="">
          {lane.rule === 'year' ? yearSummary(rows, basis.today) : monthlySummary(basis, offsets, rule)}
        </span>
      </div>

      <div id={`${id}-rows`} className="ecr-polcal-stack">
        {lane.rule === 'year' ? (
          <>
            {rows.map((row) => (
              <YearRowView key={row.year} row={row} axis={axis} today={basis.today} />
            ))}
            {/* ✎ Owner requirement: for the "whole window" rule the monthly numbers do not apply — we say so in words. */}
            {expanded && note !== undefined && (
              <p className="ecr-polcal-note" data-policy-calendar-year-note="">
                {note}
              </p>
            )}
          </>
        ) : (
          <>
            {visible.map((period) => (
              <PeriodRow key={period.periodKey} basis={basis} period={period} offsets={offsets} rule={rule} axis={axis} />
            ))}
            {expanded && note !== undefined && (
              <p className="ecr-polcal-note" data-policy-calendar-rule-note="">
                {note}
              </p>
            )}
            {expanded && basis.periods.length > visible.length && (
              <Button variant="subtle" size="xs" className="ecr-polcal-more" onClick={() => onView('all')}>
                {t('periods.policyCalendar.lane.showAll', { count: basis.periods.length })}
              </Button>
            )}
            {view === 'all' && basis.periods.length > 5 && (
              <Button variant="subtle" size="xs" className="ecr-polcal-more" onClick={() => onView('around')}>
                {t('periods.policyCalendar.lane.showFewer')}
              </Button>
            )}
          </>
        )}
      </div>
    </section>
  );
}

/**
 * ✎ policy-calendar (12.12): the policy time-boundary calendar — a shared axis (project year + tail up to the end of the project window) with
 * a monthly grid and a dotted "today" line, a lane per template. Bands and totals follow the offset DRAFT, live.
 *
 * ✎ project-window (stage 2): the axis tail runs to the end of the project window, i.e. half a year or more. To keep month labels
 * readable, each month has a minimum width, and the long axis scrolls INSIDE the calendar (the page and dialog
 * do not scroll horizontally); row labels and lane headers stay in place meanwhile.
 */
export function PolicyCalendar({
  basis,
  offsets,
  lanes,
}: {
  readonly basis: CalendarBasis;
  readonly offsets: PolicyOffsets;
  readonly lanes: readonly LaneSpec[];
}): JSX.Element {
  const axis = axisFor(
    basis,
    offsets,
    lanes.flatMap((lane) => (lane.offsets === undefined ? [] : [lane.offsets])),
  );
  const [views, setViews] = useState<Record<string, LaneView>>({});
  const firstPeriodic = lanes.find((lane) => lane.rule === 'periodic')?.key;
  const viewOf = (lane: LaneSpec): LaneView => views[lane.key] ?? (lane.key === firstPeriodic ? 'around' : 'collapsed');

  return (
    <div
      role="group"
      aria-label={t('periods.policyCalendar.calendar')}
      data-policy-calendar={basis.source}
      data-policy-calendar-months={axis.months.length}
      className="ecr-polcal-scroll"
    >
      {/* Minimum width — the row label plus 2.5rem per month: a short axis fits, a long one scrolls here. */}
      <div
        className="ecr-polcal-stack"
        style={{ minWidth: `calc(var(--ecr-polcal-label) + ${String(axis.months.length * 2.5)}rem)` }}
      >
        <AxisRow axis={axis} today={basis.today} />
        {/* Totals and bands change while the person types offsets — the screen reader hears this politely (like the old preview). */}
        <div aria-live="polite" className="ecr-polcal-stack">
          {lanes.map((lane) => (
            <Lane
              key={lane.key}
              lane={lane}
              basis={basis}
              offsets={offsets}
              axis={axis}
              view={viewOf(lane)}
              onView={(view) => setViews((all) => ({ ...all, [lane.key]: view }))}
            />
          ))}
        </div>
      </div>
    </div>
  );
}
