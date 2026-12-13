import { useState, type CSSProperties, type JSX } from 'react';
import { Button } from '@mantine/core';
import { formatDate } from '@/shared/format';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { policyCalendarPalette } from '@/shared/theme/policyCalendarPalette';
import {
  addDays,
  policyDates,
  utcMidnight,
  type PolicyOffsets,
} from './policyPreviewDates';
import {
  Phases,
  axisFor,
  axisFraction,
  currentIndex,
  isFrozen,
  lockedSegments,
  laneSummary,
  monthSegments,
  ownYearGraceDiffers,
  projectedPhase,
  visibleRange,
  yearGraceOf,
  yearHoldOf,
  yearWindowRows,
  type Axis,
  type CalendarBasis,
  type LanePeriod,
  type LaneView,
  type Phase,
  type Segment,
  type YearRow,
} from './policyCalendarModel';
import './policyCalendar.css';

/** Доріжка календаря: шаблон проєкту (або узагальнена доріжка зразка) і його правило. */
export interface LaneSpec {
  readonly key: string;
  readonly name: string;
  readonly rule: 'periodic' | 'year';
}

/**
 * Змінні кольору фаз на корені календаря — обидва набори; CSS обирає за темою (`policyCalendar.css`). Значення — з теми,
 * у компоненті літералів кольору немає (ФВ-14.11).
 */
export function paletteVariables(): CSSProperties {
  const vars: Record<string, string> = {};
  const kebab = (phase: Phase): string => phase.replace(/[A-Z]/gu, (letter) => `-${letter.toLowerCase()}`);
  for (const scheme of ['light', 'dark'] as const) {
    for (const phase of Phases) vars[`--ecr-polcal-${scheme}-${kebab(phase)}`] = policyCalendarPalette[scheme][phase];
  }
  return vars as CSSProperties;
}

/** Ключ кольору фази — той самий вигляд, що й відрізок смуги; для читалки прихований (поруч завжди є текст). */
export function PhaseKey({ phase }: { readonly phase: Phase }): JSX.Element {
  return (
    <span className="ecr-polcal-key" aria-hidden="true">
      <span className="ecr-polcal-seg" data-phase={phase} />
    </span>
  );
}

/**
 * Людська назва фази — та сама в легенді, підсумках, `aria-label` смуг і попередженні. ⚠ Ключі — літералами: сторож
 * `EndpointCoverageTests` має бачити кожен ключ, що доходить до `t()`.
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

/** Легенда фаз. */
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

/** Дата `yyyy-MM-dd` як сама ця дата (без поясу браузера): «15 Apr». */
export function shortDate(isoDate: string): string {
  const at = utcMidnight(isoDate);
  return at === null ? isoDate : formatDate(at, { day: 'numeric', month: 'short', timeZone: 'UTC' });
}

/** Повна дата для читалки: «15 Apr 2026». */
export function fullDate(isoDate: string): string {
  const at = utcMidnight(isoDate);
  return at === null ? isoDate : formatDate(at, { dateStyle: 'medium', timeZone: 'UTC' });
}

/** Підпис періоду в рядку смуги й у впливі: «February 2026», «Q1 2026». */
export function periodLabel(periodKey: number, kind: CalendarBasis['kind']): string {
  return formatPeriodKey(periodKey, kind);
}

/** Короткий підпис у підсумку доріжки: місяць — «Mar», решта — як `formatPeriodKey`. */
function shortPeriod(periodKey: number, kind: CalendarBasis['kind']): string {
  if (kind !== 'Monthly') return formatPeriodKey(periodKey, kind);
  const year = Math.trunc(periodKey / 100);
  return formatDate(new Date(Date.UTC(year, periodKey - year * 100 - 1, 1)), { month: 'short', timeZone: 'UTC' });
}

/** «next: Oct locks Dec 15» — у яку фазу перейде період і коли. */
function nextText(phase: Phase, params: { readonly period: string; readonly date: string }): string {
  if (phase === 'late') return t('periods.policyCalendar.summary.nextLate', params);
  if (phase === 'locked') return t('periods.policyCalendar.summary.nextLocks', params);
  return t('periods.policyCalendar.summary.nextOpens', params);
}

/** Сітка місяців і лінія «сьогодні» — однакові для осі й кожної смуги. */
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

/** Вісь: підписи місяців і «Today, 12 Dec». */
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
          // Рік — на першому місяці й на кожному січні: вісь перетинає межу року.
          const withYear = index === 0 || month.endsWith('-01-01');
          return (
            <span
              key={month}
              className="ecr-polcal-month-label"
              style={{ insetInlineStart: `${String(axisFraction(axis, month) * 100)}%` }}
            >
              {formatDate(at, { month: 'short', timeZone: 'UTC' })}
              {/* Рік — окремим рядком над місяцем: «Jan 27» в одному рядку ширший за крок осі й наповзав на сусіда. */}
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

/** Рядок місяця (кварталу, року) місячного правила. */
function PeriodRow({
  basis,
  period,
  offsets,
  axis,
}: {
  readonly basis: CalendarBasis;
  readonly period: LanePeriod;
  readonly offsets: PolicyOffsets;
  readonly axis: Axis;
}): JSX.Element {
  const label = periodLabel(period.periodKey, basis.kind);
  const dates = policyDates(period, offsets);
  const now = phaseText(projectedPhase(basis, period, offsets));

  // ⛔ Заблокований місяць нові зсуви не відкривають (`PeriodStateCatchUp`): смуга — суцільно «заблоковано» від його
  // початку, а не відрізки чернетки, які обіцяли б «вчасно» там, де сервер лишить Closed.
  const lockedForGood = period.state === 'Closed';
  // UAT 12.12: смуга заблокованого — за ФАКТИЧНИМИ межами сервера (коли був вчасно, пізно і з якого дня заблоковано).
  const segments: Segment[] = lockedForGood ? lockedSegments(period, axis) : monthSegments(period, offsets, yearHoldOf(basis, offsets), axis);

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
  else if (period.reopened && isFrozen(basis, period)) aria = t('periods.policyCalendar.bar.reopened', { period: label, state: now });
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

function monthlySummary(basis: CalendarBasis, offsets: PolicyOffsets): string {
  const summary = laneSummary(basis, offsets);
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
  offsets,
  saved,
  axis,
  view,
  onView,
  projectCode,
}: {
  readonly lane: LaneSpec;
  readonly basis: CalendarBasis;
  readonly offsets: PolicyOffsets;
  readonly saved: PolicyOffsets | null;
  readonly axis: Axis;
  readonly view: LaneView;
  readonly onView: (view: LaneView) => void;
  readonly projectCode: string | undefined;
}): JSX.Element {
  const expanded = view !== 'collapsed';
  const rows = lane.rule === 'year' ? yearWindowRows(basis, offsets, axis) : [];
  const current = currentIndex(basis);
  const [from, to] = visibleRange(basis.periods.length, current, view);
  const visible = basis.periods.slice(from, to);
  const id = `policy-lane-${lane.key}`;
  let pill: string;
  if (lane.rule === 'year') pill = t('periods.policyCalendar.lane.pillYear');
  else pill = basis.kind === 'Monthly' ? t('periods.policyCalendar.lane.pillMonthly') : t('periods.policyCalendar.lane.pillPeriodic');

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
        <span className="ecr-polcal-summary" data-policy-calendar-summary="">
          {lane.rule === 'year' ? yearSummary(rows, basis.today) : monthlySummary(basis, offsets)}
        </span>
      </div>

      <div id={`${id}-rows`} className="ecr-polcal-stack">
        {lane.rule === 'year' ? (
          <>
            {rows.map((row) => (
              <YearRowView key={row.year} row={row} axis={axis} today={basis.today} />
            ))}
            {/* ✎ Вимога власника: для шаблону з вікном року місячні числа не діють — кажемо це словами. */}
            {expanded && (
              <p className="ecr-polcal-note" data-policy-calendar-year-note="">
                {t('periods.policyCalendar.lane.yearNote')}
              </p>
            )}
            {/* ⛔ Сервер тримає власне зміщення проєкту (знімок на мить створення) — поле «Year grace» його не рухає. */}
            {basis.source === 'project' && projectCode !== undefined && ownYearGraceDiffers(basis, saved, offsets) && (
              <p className="ecr-polcal-note" data-policy-calendar-own-year-grace="">
                {t('periods.policyCalendar.lane.ownYearGrace', { project: projectCode, days: yearGraceOf(basis, offsets) })}
              </p>
            )}
          </>
        ) : (
          <>
            {visible.map((period) => (
              <PeriodRow key={period.periodKey} basis={basis} period={period} offsets={offsets} axis={axis} />
            ))}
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
 * ✎ policy-calendar (12.12): календар часових меж політики — спільна вісь (рік проєкту + хвіст пізніх правок) із
 * місячною сіткою й пунктиром «сьогодні», доріжка на кожен шаблон. Смуги й підсумки — від ЧЕРНЕТКИ зсувів, живцем.
 */
export function PolicyCalendar({
  basis,
  offsets,
  saved,
  lanes,
  projectCode,
}: {
  readonly basis: CalendarBasis;
  readonly offsets: PolicyOffsets;
  /** Збережена політика (для примітки про власне зміщення року); нова — `null`. */
  readonly saved: PolicyOffsets | null;
  readonly lanes: readonly LaneSpec[];
  readonly projectCode?: string | undefined;
}): JSX.Element {
  const axis = axisFor(basis, offsets);
  const [views, setViews] = useState<Record<string, LaneView>>({});
  const firstPeriodic = lanes.find((lane) => lane.rule === 'periodic')?.key;
  const viewOf = (lane: LaneSpec): LaneView => views[lane.key] ?? (lane.key === firstPeriodic ? 'around' : 'collapsed');

  return (
    <div
      role="group"
      aria-label={t('periods.policyCalendar.calendar')}
      data-policy-calendar={basis.source}
      className="ecr-polcal-stack"
    >
      <AxisRow axis={axis} today={basis.today} />
      {/* Підсумки й смуги змінюються, поки людина вводить зсуви, — читалка чує це ввічливо (як і давнє прев'ю). */}
      <div aria-live="polite" className="ecr-polcal-stack">
        {lanes.map((lane) => (
          <Lane
            key={lane.key}
            lane={lane}
            basis={basis}
            offsets={offsets}
            saved={saved}
            axis={axis}
            view={viewOf(lane)}
            onView={(view) => setViews((all) => ({ ...all, [lane.key]: view }))}
            projectCode={projectCode}
          />
        ))}
      </div>
    </div>
  );
}
