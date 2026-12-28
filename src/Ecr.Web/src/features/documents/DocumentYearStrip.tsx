import type { JSX } from 'react';
import { VisuallyHidden } from '@mantine/core';
import { Link } from 'react-router-dom';
import type { components } from '@/api/schema';
import type { PeriodCalendarDto } from '@/api/types';
import { formatMonthName } from '@/shared/format';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { siteUntilText } from '@/shared/siteMoment';
import { periodNameOf } from './documentPeriod';
import { StripLegend, stripCell, type StripCell } from './yearStripModel';
import { monthQuery } from '@/shared/documentMonth';

type DocumentPeriodState = components['schemas']['DocumentPeriodState'];
type DocumentReopenedPeriod = components['schemas']['DocumentReopenedPeriod'];

/**
 * ✎ 10.11: the exception term "month opened for the document" — in the SITE time zone (the same `siteUntilText` as the
 * month row of "Projects → Periods" and the document banner); until the calendar arrives — the browser time zone.
 */
function reopenedUntilText(value: string, zone: string | null | undefined): string {
  if (zone === null || zone === undefined || zone === '') return formatDateTime(value);
  return siteUntilText(value, zone) ?? formatDateTime(value);
}

/** Columns of the strip: the months of the year (human 07.11: "12-month strip"). */
const Months = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12] as const;

/** How many periods the year of a project has; a calendar of the project's own (`Custom`) has as many as it lists. */
const PeriodsInYear: Readonly<Record<string, number>> = { Quarterly: 4, Yearly: 1 };

/**
 * The cells of the year: the periods the project has, each over the months it takes, so the letters above stay true for a quarter and a year.
 * Periods of the project's own take a column each.
 */
function stripPeriods(year: number, kind: string | null | undefined, known: readonly number[]): readonly { periodKey: number; span: number }[] {
  if (kind === 'Custom') {
    return [...new Set(known)]
      .filter((key) => Math.trunc(key / 100) === year)
      .sort((a, b) => a - b)
      .map((periodKey) => ({ periodKey, span: 1 }));
  }
  const count = PeriodsInYear[kind ?? ''] ?? Months.length;

  return Months.slice(0, count).map((sequence) => ({ periodKey: year * 100 + sequence, span: Months.length / count }));
}

/**
 * Cell state caption — as LITERALS of keys (the catalog guard `EndpointCoverageTests` reads literals).
 */
export function stripCellLabel(cell: StripCell): string {
  switch (cell) {
    case 'open':
      return t('documents.strip.open');
    case 'late':
      return t('documents.strip.late');
    case 'submitted':
      return t('documents.strip.submitted');
    case 'approved':
      return t('documents.strip.approved');
    case 'returned':
      return t('documents.strip.returned');
    case 'locked':
      return t('documents.strip.locked');
    case 'reopened':
      return t('documents.strip.reopened');
    case 'notOpen':
      return t('documents.strip.notOpen');
    // ✎ B147: the same caption as in the "no approval" document chip (`NoApprovalChip`).
    case 'noApproval':
      return t('workflow.noApproval');
    default:
      return t('documents.strip.unknown');
  }
}

/** Mark in a cell (not only colour): ✓ approved, ✕ — returned, ! — late edits; lock — locked (SVG, not emoji). */
const Marks: Readonly<Partial<Record<StripCell, string>>> = { approved: '✓', returned: '✕', late: '!', noApproval: '–' };

function LockMark(): JSX.Element {
  return (
    <svg width="9" height="9" viewBox="0 0 12 12" aria-hidden="true" focusable="false">
      <path d="M2 5.5h8V11H2z" fill="currentColor" />
      <path d="M4 5.5V4a2 2 0 0 1 4 0v1.5" fill="none" stroke="currentColor" strokeWidth="1.4" />
    </svg>
  );
}

/** ✎ 10.11: open lock — "Reopened for this document" (a mark, not only colour; the shackle is raised and moved aside). */
function OpenLockMark(): JSX.Element {
  return (
    <svg width="9" height="9" viewBox="0 0 12 12" aria-hidden="true" focusable="false" data-mark="open-lock">
      <path d="M2 5.5h8V11H2z" fill="currentColor" />
      <path d="M4 5.5V3.5a2 2 0 0 1 3.9-.6" fill="none" stroke="currentColor" strokeWidth="1.4" />
    </svg>
  );
}

function CellMark({ cell }: { readonly cell: StripCell }): JSX.Element | string {
  if (cell === 'locked') return <LockMark />;
  if (cell === 'reopened') return <OpenLockMark />;
  return Marks[cell] ?? '';
}

function CellBox({ cell, current = false }: { readonly cell: StripCell; readonly current?: boolean }): JSX.Element {
  return (
    <span className="ecr-year-strip-box" data-cell={cell} data-current={current ? 'true' : undefined} aria-hidden="true">
      <CellMark cell={cell} />
    </span>
  );
}

/**
 * ✎ Period clarity (human 07.11, item e) + ✎ g3 (mockup 08.11): a strip of the year in the document row, a cell for each
 * period of the project. A cell is a link that opens the document on this period (`/documents/{id}?periodKey=…`), with `aria-label`
 * "March 2026: Locked" — the state not only by colour. The state is `stripCell` (document approval + project period state).
 */
export function DocumentYearStrip({
  documentId,
  businessKey,
  year,
  periodStates,
  calendar,
  reopenedPeriods,
  periodKind = calendar?.periodKind,
}: {
  readonly documentId: number;
  readonly businessKey: string;
  readonly year: number;
  readonly periodStates: readonly DocumentPeriodState[] | null | undefined;
  /** Calendar of the document's project; `undefined` — not arrived yet (unsubmitted months — "unknown"). */
  readonly calendar: PeriodCalendarDto | undefined;
  /** ✎ 10.11: active exceptions "month opened for THIS document" (`reopenedPeriods` of the list row). */
  readonly reopenedPeriods?: readonly DocumentReopenedPeriod[] | null | undefined;
  /** `PeriodKind` of the project; the row knows it before the calendar comes. */
  readonly periodKind?: string | null | undefined;
}): JSX.Element {
  const byKey = new Map((periodStates ?? []).map((entry) => [entry.periodKey, entry.state]));
  const periodByKey = new Map((calendar?.periods ?? []).map((period) => [period.periodKey, period]));
  const reopenedByKey = new Map((reopenedPeriods ?? []).map((entry) => [entry.periodKey, entry.openUntil]));

  return (
    <ul className="ecr-year-strip" aria-label={t('documents.yearStripLabel', { key: businessKey, year })}>
      {stripPeriods(year, periodKind, [...periodByKey.keys(), ...byKey.keys()]).map(({ periodKey, span }) => {
        const period = periodByKey.get(periodKey);
        const reopenedUntil = reopenedByKey.get(periodKey);
        const cell = stripCell(byKey.get(periodKey) ?? null, period?.state ?? null, reopenedUntil !== undefined);
        const state =
          cell === 'reopened' && reopenedUntil !== undefined
            ? t('documents.strip.reopenedUntil', { until: reopenedUntilText(reopenedUntil, calendar?.timeZoneId) })
            : stripCellLabel(cell);
        const label = t('documents.monthState', { month: periodNameOf(periodKey, periodKind), state });

        return (
          <li key={periodKey} {...(span === 1 ? {} : { style: { gridColumn: `span ${String(span)}` } })}>
            <Link
              to={`/documents/${String(documentId)}?${monthQuery(periodKey)}`}
              className="ecr-year-strip-cell"
              aria-label={label}
              title={label}
              data-month={periodKey}
              data-cell={cell}
              data-current={period?.isCurrent === true ? 'true' : undefined}
            >
              <CellBox cell={cell} current={period?.isCurrent === true} />
            </Link>
          </li>
        );
      })}
    </ul>
  );
}

/** Strip column header: first letters of the months above the cells (like `.ms.hd` in the mockup). */
export function DocumentYearStripHeader({ year }: { readonly year: number }): JSX.Element {
  return (
    <span className="ecr-year-strip-head">
      <VisuallyHidden>{t('documents.months', { year })}</VisuallyHidden>
      <span className="ecr-year-strip ecr-year-strip-letters" aria-hidden="true">
        {Months.map((month) => (
          <span key={month} className="ecr-year-strip-letter">
            {formatMonthName(month).slice(0, 1)}
          </span>
        ))}
      </span>
    </span>
  );
}

/** Strip legend under the filters (row g3: "with a legend"). */
export function DocumentYearStripLegend(): JSX.Element {
  return (
    <div className="ecr-year-strip-legend" role="group" aria-label={t('documents.strip.legend')} data-year-strip-legend="">
      <span className="ecr-year-strip-legend-title">{t('documents.strip.legend')}</span>
      {StripLegend.map((cell) => (
        <span key={cell} className="ecr-year-strip-legend-item">
          <CellBox cell={cell} />
          {stripCellLabel(cell)}
        </span>
      ))}
      <span className="ecr-year-strip-legend-item">
        <CellBox cell="open" current />
        {t('documents.strip.current')}
      </span>
    </div>
  );
}
