import { Suspense, useCallback, useId, useMemo, useRef, useState, type JSX, type KeyboardEvent } from 'react';
import { Text, TextInput, type MantineSize } from '@mantine/core';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import type { PeriodStateSummary } from './periodStates';
import { useFieldDraft } from './useFieldDraft';

import './PeriodPicker.css';
import { InlineNotLoaded, lazyPart } from './lazyPart';

/**
 * ⛔ The period grid and everything about period state (calendar query, chip, "closes in")
 * — in lazy chunks (UI-13, budget `D-132`): the period picker stands statically on
 * six pages, while the state is needed only by the document list. A static
 * import of `formatDate`/`formatCount`/`useQueries` from here moved shared
 * modules into the chunks of these pages (+3…5 KB gzip).
 */
const PeriodMonthGrid = lazyPart(() => import('./PeriodMonthGrid'), InlineNotLoaded);
const PeriodStatesLoader = lazyPart(() => import('./periodStates').then((m) => ({ default: m.PeriodStatesLoader })), InlineNotLoaded);
const PeriodStateChip = lazyPart(() => import('./periodStates').then((m) => ({ default: m.PeriodStateChip })), InlineNotLoaded);
const PeriodDeadline = lazyPart(() => import('./periodStates').then((m) => ({ default: m.PeriodDeadline })), InlineNotLoaded);

/**
 * `PeriodPicker` (directive No. 15 §2, Layer 3, UI-06; the same task as
 * `DIRECTIVE-14-UIUX.md` U.3, DoD: "the arrow from December leads to January of the next
 * year by the calendar, not `+1`").
 *
 * ⛔ Replaces the bare `NumberInput` labeled `Period: 202609`
 * (`DIRECTIVE-14-UIUX.md:110-112`): the user had to know the ENCODING
 * `periodKey` (`YYYYMM`), and an arrow from `…12` with `+1` arithmetic led to `…13` —
 * an invalid period. `R-A6` explicitly forbids deriving the month from `PeriodKey`
 * by arithmetic, and the old field invited exactly that.
 *
 * ⚠ Fact gap (directive, not judgment): `docs/build/DIRECTIVE-15-FRONTEND.md:129`
 * requires "month/quarter/year by the template's period type", but a period type
 * (`PeriodType`) exists NOWHERE in the system — neither in `api/schema.d.ts`, nor in
 * the backend (checked with `git grep -i periodtype` over the whole repository, zero
 * matches), nor an endpoint listing project periods (`GET /projects/{id}/periods`
 * from the same U.3 does not exist either). So this version supports only MONTHLY
 * granularity — exactly what the current `periodKey` (`YYYYMM`) encodes in
 * `DocumentsPage`/`DocumentPage` today. Switching month/quarter/year
 * is a separate step waiting for backend data; recorded in the PR report.
 *
 * ⚠ The `periodKey` format does NOT change: `value`/`onChange` stay
 * `number | null`, as in the replaced `NumberInput` — callers of this
 * component are substituted into the same `useUrlNumber('periodKey')`.
 */

const YearMultiplier = 100;
const FirstMonth = 1;
const LastMonth = 12;
/** Year bounds — the same as in `PeriodKey.IsValid` on the server (`Ecr.Domain/ValueObjects/PeriodKey.cs`). */
const FirstYear = 1900;
const LastYear = 9999;

interface ParsedPeriod {
  readonly year: number;
  readonly month: number;
}

/** Parses `periodKey` (`YYYYMM`) into year and month; `null` — the value is not a period. */
function parsePeriodKey(value: number): ParsedPeriod | null {
  if (!Number.isFinite(value)) return null;

  const year = Math.trunc(value / YearMultiplier);
  const month = value - year * YearMultiplier;

  if (month < FirstMonth || month > LastMonth) return null;

  return { year, month };
}

/**
 * Whether the typed value is a COMPLETE valid `periodKey`: an integer, year `1900..9999`
 * (i.e. exactly six digits), month `01..12`.
 *
 * ⛔ Only such a value goes to `onChange`. Previously every intermediate
 * digit went there: typing `202608` produced `2`, `20`, `202`, `2026`, `20260` — and each
 * became `?periodKey=` in the address and a request to the server, which honestly
 * answered `422` (`PeriodKey.Parse`). Live stand: 5 × `422` on `/` and
 * 5 × `422` on `/admin/campaign` per one typing.
 */
export function isCompletePeriodKey(value: number): boolean {
  if (!Number.isInteger(value)) return false;

  const parsed = parsePeriodKey(value);

  return parsed !== null && parsed.year >= FirstYear && parsed.year <= LastYear;
}

function toPeriodKey(period: ParsedPeriod): number {
  return period.year * YearMultiplier + period.month;
}

/**
 * The adjacent period BY CALENDAR, not `periodKey ± 1`.
 *
 * ⛔ Proof by mutation: replacing the body with `value + delta` leaves `202512 → 1`
 * the "next" step equal to `202513` — an invalid periodKey, and
 * `PeriodPicker.test.tsx` catches this (`shiftPeriod` is tested directly and through
 * a click on the arrow).
 */
function shiftPeriod(value: number, delta: -1 | 1): number | null {
  const parsed = parsePeriodKey(value);
  if (parsed === null) return null;

  let { year, month } = parsed;
  month += delta;

  if (month > LastMonth) {
    month = FirstMonth;
    year += 1;
  } else if (month < FirstMonth) {
    month = LastMonth;
    year -= 1;
  }

  return toPeriodKey({ year, month });
}

/**
 * How many periods in a year by the project's periodicity (`X-34`).
 *
 * ⛔ `PeriodKey = Year*100 + Sequence` (`R-A6`): in a quarterly project 202504 is
 * the FOURTH QUARTER, and the label "April 2025" and the step ›  from 202504 to 202505
 * (a nonexistent period) would lie exactly about what the person is choosing.
 */
function periodsPerYear(kind: string | undefined): number {
  if (kind === 'Quarterly') return 4;
  if (kind === 'Yearly') return 1;

  return LastMonth;
}

/** Adjacent period for NON-monthly periodicity: the number cycles within the year. */
function shiftSequence(value: number, delta: -1 | 1, perYear: number): number | null {
  const parsed = parsePeriodKey(value);
  if (parsed === null || parsed.month > perYear) return null;

  let { year, month } = parsed;
  month += delta;

  if (month > perYear) {
    month = 1;
    year += 1;
  } else if (month < 1) {
    month = perYear;
    year -= 1;
  }

  return toPeriodKey({ year, month });
}

/** Period label in the interface language ("September 2026"), or `undefined` for an invalid value. */
function periodCaption(value: number, kind?: string): string | undefined {
  // ⚠ `X-34`/`A2-10`: quarter and year — by periodicity; month — from the catalog (formatter `A2-10`).
  const formatted = formatPeriodKey(value, kind);

  return formatted.length > 0 ? formatted : undefined;
}

interface PeriodPickerProps {
  /** `periodKey` (`YYYYMM`), as in the address (`FR-14.29`); `null` — no period selected. */
  readonly value: number | null;
  /**
   * Called only with a COMPLETE valid `periodKey` (`isCompletePeriodKey`) or
   * with `null` when the field is cleared; intermediate typed digits do not reach here.
   * Each caller decides for itself what
   * to do with `null` (narrow the filter to "no period", or keep the previous
   * `periodKey`) — `PeriodPicker` does not impose this decision.
   */
  readonly onChange: (value: number | null) => void;
  /**
   * Visible label above the control. ✎ UI-13: without the prop there is no label above the control
   * (mockup: the segmented control itself says it is a period), and
   * the field's accessible name is `documents.period`, as before.
   */
  readonly label?: string;
  readonly size?: MantineSize;
  readonly miw?: number | string;
  readonly disabled?: boolean;
  readonly id?: string;
  /**
   * Project periodicity (`PeriodKind`: `Monthly`/`Quarterly`/`Yearly`/`Custom`).
   *
   * ⚠ Optional and added, not changed (`X-34`): without it the behavior is the
   * same as it was (monthly). A caller that knows the project passes it — and
   * the label and arrow step go by quarters or years.
   */
  readonly periodKind?: string | undefined;
  /**
   * Projects whose calendars give the period state (UI-13): the "Open" chip, badges in
   * the grid and the label "closes in N days · date". Without the prop — period selection without
   * state, as in forms.
   */
  readonly projectIds?: readonly number[] | undefined;
  /**
   * Allowed `periodKey`s of the project (project calendar, `PeriodCalendarDto.periods`). With it the arrows
   * walk through this list and are disabled on the first/last period, the grid disables the other
   * months, and a typed key outside the list does not go to `onChange` (the server would answer `ECR-PRD-0422`).
   * Without the prop - calendar behavior, as it was.
   */
  readonly periods?: readonly number[] | undefined;
}

/** Neighbor in the sorted list of allowed periods: the nearest smaller/larger than `from`. */
export function neighbourIn(periods: readonly number[], from: number, delta: -1 | 1): number | null {
  let best: number | null = null;
  for (const key of periods) {
    if (delta === 1 && key > from && (best === null || key < best)) best = key;
    if (delta === -1 && key < from && (best === null || key > best)) best = key;
  }

  return best;
}

/**
 * Reporting period selection per the mockup (UI-13, `KIT.md` §6.7, `kit.js`
 * `PeriodPicker`): one segmented control `‹ [calendar] September 2026 ○ Open ›`,
 * a click or ↓ opens the grid of the year's periods with state, next to it — "Open · closes in
 * 12 days · 30 Sep 2026».
 *
 * ⛔ The person sees the period name both out of focus and IN FOCUS (previously in focus the
 * field showed the technical `202610`). Key typing remains: focus selects
 * the name, and the very first digit replaces it with a `YYYYMM` entry; only while the person
 * is typing does the field show what was typed.
 */
export function PeriodPicker({
  value,
  onChange,
  label,
  size = 'xs',
  miw = 130,
  disabled = false,
  id,
  periodKind,
  projectIds,
  periods,
}: PeriodPickerProps): JSX.Element {
  /*
   * ⛔ An incomplete entry lives ONLY here, in the field, and does not go to `onChange`: see
   * `isCompletePeriodKey`.
   *
   * ⛔ While the field is in focus, it shows EXACTLY what was typed — the external `value` does not
   * write into it (`useFieldDraft`). Previously the draft "went stale" as soon as
   * `value` changed from outside, and the field showed `value` again: auto-selecting
   * the period on `/` appended `202609` to a just-cleared field, and typing `202608`
   * produced `202608202609` (live stand, 5 of 5). A belated address echo
   * with slow rendering would do the same. From outside (arrow, "Back",
   * navigation) `value` is accepted when the field is not in focus.
   */
  const external = value === null ? '' : String(value);
  const field = useFieldDraft<string>(external);
  const draft = field.value;
  const local = /^\d{6}$/.test(draft) ? Number(draft) : null;
  const allowed = useMemo(() => (periods === undefined ? undefined : new Set(periods)), [periods]);
  const isAllowed = (key: number): boolean => allowed === undefined || allowed.has(key);
  const complete = local !== null && isCompletePeriodKey(local) && isAllowed(local);
  // ⚠ The person is typing a key: the field shows what was typed, not the name (see the component description).
  const [typing, setTyping] = useState(false);
  const [open, setOpen] = useState<false | 'field' | 'grid'>(false);
  const [states, setStates] = useState<ReadonlyMap<number, PeriodStateSummary> | undefined>(undefined);
  const anchor = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLInputElement>(null);
  const generatedId = useId();
  const inputId = id ?? generatedId;

  // ⚠ Arrows step from what was typed only when it is complete; from an incomplete one —
  // from the CURRENT period, as before.
  const current = complete ? local : value;
  const perYear = periodsPerYear(periodKind);
  // ⚠ Monthly (and unknown) periodicity — the same calendar step as it
  // was; the rest — the number within the year (`X-34`).
  const step = (from: number, delta: -1 | 1): number | null =>
    periods !== undefined
      ? neighbourIn(periods, from, delta)
      : perYear === LastMonth
        ? shiftPeriod(from, delta)
        : shiftSequence(from, delta, perYear);
  const prevValue = current === null ? null : step(current, -1);
  const nextValue = current === null ? null : step(current, 1);
  // ⚠ While the entry is incomplete, the previous period's name would lie — then the field shows what was typed.
  const caption = complete ? periodCaption(local, periodKind) : undefined;
  const shown = typing && field.focused ? draft : (caption ?? draft);

  const summary = complete ? states?.get(local) : undefined;
  const gridYear = current !== null ? Math.trunc(current / YearMultiplier) : new Date().getFullYear();

  const commit = (next: number | null): void => {
    setTyping(false);
    field.setValue(next === null ? '' : String(next));
    onChange(next);
  };

  const handleInput = (raw: string): void => {
    const next = raw.replace(/\D/g, '');
    setTyping(true);
    setOpen(false);
    field.setValue(next);

    if (next === '') {
      onChange(null);
    } else if (/^\d{6}$/.test(next) && isCompletePeriodKey(Number(next)) && isAllowed(Number(next))) {
      onChange(Number(next));
    }
  };

  const close = useCallback((returnFocus: boolean): void => {
    setOpen(false);
    if (returnFocus) input.current?.focus();
  }, []);

  const handleFieldKey = (event: KeyboardEvent<HTMLInputElement>): void => {
    if (event.key === 'ArrowDown' && !disabled) {
      event.preventDefault();
      setOpen('grid');
    } else if (event.key === 'Escape' && open !== false) {
      event.preventDefault();
      setOpen(false);
    } else if (event.key === 'Enter' && !event.nativeEvent.isComposing && complete) {
      /*
       * A4-02: Enter on a COMPLETE period is a confirmation: the field gives up focus and shows the name ("September 2026"),
       * the same on all screens. Enter does not touch an incomplete entry: focus stays, keep typing.
       */
      setOpen(false);
      event.currentTarget.blur();
    }
  };

  const fieldLabel = label ?? t('documents.period');

  return (
    <div className="ecr-period-anchor" ref={anchor}>
      {label !== undefined && (
        <Text component="label" htmlFor={inputId} size="sm" fw={500}>
          {label}
        </Text>
      )}
      <div className="ecr-period-row">
        <div className="ecr-period" role="group" aria-label={t('period.group')}>
          <button
            type="button"
            aria-label={t('period.previous')}
            disabled={disabled || prevValue === null}
            onClick={() => commit(prevValue)}
          >
            <Chevron direction="left" />
          </button>

          <div className="ecr-period-field">
            <button
              type="button"
              className="ecr-period-calendar"
              aria-label={t('period.choose')}
              aria-haspopup="dialog"
              aria-expanded={open !== false}
              disabled={disabled}
              onClick={() => setOpen(open === false ? 'grid' : false)}
            >
              <CalendarIcon />
            </button>
            <TextInput
              id={inputId}
              ref={input}
              variant="unstyled"
              size={size}
              miw={miw}
              aria-label={label === undefined ? fieldLabel : undefined}
              inputMode="numeric"
              autoComplete="off"
              disabled={disabled}
              value={shown}
              onChange={(event) => handleInput(event.currentTarget.value)}
              onClick={() => {
                if (!disabled && open === false) setOpen('field');
              }}
              onKeyDown={handleFieldKey}
              onFocus={(event) => {
                field.onFocus();
                // The name is selected: the very first digit replaces it with a `YYYYMM` key entry.
                const target = event.currentTarget;
                queueMicrotask(() => target.select());
              }}
              // ⚠ An incomplete entry abandoned by focus returns the field to the current
              // period: otherwise the field would show "2026" while the list shows a different period.
              // A complete entry stays: `value` at this moment may still carry a belated
              // address echo, and pulling it in would erase what was typed.
              onBlur={() => {
                field.onBlur();
                setTyping(false);
                if (!complete) field.setValue(external);
              }}
            />
            {summary?.uniform === true && (
              <Suspense fallback={null}>
                <PeriodStateChip summary={summary} />
              </Suspense>
            )}
          </div>

          <button
            type="button"
            aria-label={t('period.next')}
            disabled={disabled || nextValue === null}
            onClick={() => commit(nextValue)}
          >
            <Chevron direction="right" />
          </button>
        </div>

        {summary !== undefined && (
          <Suspense fallback={null}>
            <PeriodDeadline summary={summary} />
          </Suspense>
        )}
      </div>

      {open !== false && (
        <Suspense fallback={null}>
          <PeriodMonthGrid
            year={gridYear}
            perYear={perYear}
            periodKind={periodKind}
            value={current}
            allowed={allowed}
            states={states}
            anchor={anchor}
            focusOnOpen={open === 'grid'}
            onPick={(key) => {
              commit(key);
              close(true);
            }}
            onClose={close}
          />
        </Suspense>
      )}

      {projectIds !== undefined && projectIds.length > 0 && (
        <Suspense fallback={null}>
          <PeriodStatesLoader projectIds={projectIds} onChange={setStates} />
        </Suspense>
      )}
    </div>
  );
}

function Chevron({ direction }: { direction: 'left' | 'right' }): JSX.Element {
  return (
    <svg width={14} height={14} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} aria-hidden="true">
      <path d={direction === 'left' ? 'M15 6l-6 6 6 6' : 'M9 6l6 6-6 6'} />
    </svg>
  );
}

function CalendarIcon(): JSX.Element {
  return (
    <svg width={14} height={14} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} aria-hidden="true">
      <rect x={3} y={5} width={18} height={16} rx={2} />
      <path d="M3 10h18M8 3v4M16 3v4" />
    </svg>
  );
}
