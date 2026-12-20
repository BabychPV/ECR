import { useEffect, useLayoutEffect, useRef, type JSX, type KeyboardEvent, type RefObject } from 'react';
import { formatMonthName, formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { PeriodStateIcon, periodStateText, type PeriodStateSummary } from './periodStates';

/** Columns in the grid (mockup `.months`: 3 × 4); in a narrow window CSS gives 2 — then we count from the layout. */
const Columns = 3;
/** Dropdown margin from the window edges, px (`max-width = window − 16 px`). */
const ViewportGutter = 8;

/** How many columns the grid actually has (a CSS media query can give 2); jsdom without layout — `Columns`. */
function columnsOf(element: HTMLElement | null): number {
  if (element === null) return Columns;
  const template = getComputedStyle(element).gridTemplateColumns.trim();
  const count = template === '' || template === 'none' ? 0 : template.split(/\s+/).length;

  return count > 0 && count <= Columns ? count : Columns;
}

/**
 * Period selection dropdown (UI-13, mockup `48-period-picker-open.png`,
 * `kit.js` `PeriodPicker`): heading "Reporting period · 2026" and a grid
 * of the year's periods with a status badge.
 *
 * ⚠ A lazy chunk (`PeriodPicker.tsx`): only the control itself goes into the static route bundle,
 * the grid — on first open (budget `D-132`).
 *
 * ⛔ Own positioning (absolute under the control), not Mantine's `Popover`:
 * that pulls `@floating-ui/react` — +8 KB gzip to the page, as with `Tooltip`
 * in the menu (`NavRouteLink.tsx`).
 *
 * Keyboard: arrows — adjacent period (up/down — by a row), Home/End —
 * first/last, Enter/Space — select, Esc — close and return focus to
 * the control, Tab — close and move on.
 */
export default function PeriodMonthGrid({
  year,
  perYear,
  periodKind,
  value,
  states,
  allowed,
  anchor,
  onPick,
  onClose,
  focusOnOpen,
}: {
  year: number;
  perYear: number;
  periodKind: string | undefined;
  value: number | null;
  states: ReadonlyMap<number, PeriodStateSummary> | undefined;
  /** Allowed periods of the project; the other months are disabled. undefined - all. */
  allowed?: ReadonlySet<number> | undefined;
  /** Control wrapper: a click outside it closes the grid. */
  anchor: RefObject<HTMLElement | null>;
  onPick: (periodKey: number) => void;
  /** `returnFocus` — return focus to the control (Esc), rather than leave it where the person went. */
  onClose: (returnFocus: boolean) => void;
  /** First focus — on the selected period (opened by button or arrow); `false` — focus stays in the field where the person is typing. */
  focusOnOpen: boolean;
}): JSX.Element {
  const keys = Array.from({ length: perYear }, (_, index) => year * 100 + index + 1);
  const grid = useRef<HTMLDivElement>(null);
  const pop = useRef<HTMLDivElement>(null);

  /*
   * ⛔ The dropdown is always within the window (live stand, window ~600 px: the third grid column
   * — March/June/September/December — was cut off by the right edge). Own positioning
   * (without `Popover`, see above) now has collisions too: a shift to the left so the right edge does not go
   * beyond `window − ViewportGutter`, but not further left than `ViewportGutter`; if there is no room below and
   * there is above — it opens upward. Width is limited by CSS (`min(18.75rem, 100vw − 16px)`).
   */
  useLayoutEffect(() => {
    const element = pop.current;
    if (element === null) return undefined;

    const place = (): void => {
      element.style.left = '0px';
      element.style.top = '';
      element.style.bottom = '';
      const rect = element.getBoundingClientRect();
      const width = document.documentElement.clientWidth || window.innerWidth;
      const height = window.innerHeight;
      let shift = 0;
      if (rect.right > width - ViewportGutter) shift = width - ViewportGutter - rect.right;
      if (rect.left + shift < ViewportGutter) shift = ViewportGutter - rect.left;
      element.style.left = `${shift}px`;

      const anchorRect = anchor.current?.getBoundingClientRect();
      if (anchorRect !== undefined && rect.bottom > height && anchorRect.top - rect.height - 4 >= 0) {
        element.style.top = 'auto';
        element.style.bottom = 'calc(100% + 4px)';
      }
    };

    place();
    window.addEventListener('resize', place);

    return () => window.removeEventListener('resize', place);
  }, [anchor]);

  useEffect(() => {
    const close = (event: MouseEvent): void => {
      if (anchor.current !== null && !anchor.current.contains(event.target as Node)) onClose(false);
    };
    document.addEventListener('mousedown', close);

    return () => document.removeEventListener('mousedown', close);
  }, [anchor, onClose]);

  useEffect(() => {
    if (!focusOnOpen) return;
    const buttons = Array.from(grid.current?.querySelectorAll<HTMLButtonElement>('button:not(:disabled)') ?? []);
    (buttons.find((button) => button.getAttribute('aria-current') === 'true') ?? buttons[0])?.focus();
    // ⚠ Only on opening: changing the value with an arrow must not yank focus.
  }, []);

  const focusAt = (index: number): void => {
    const buttons = grid.current?.querySelectorAll<HTMLButtonElement>('button:not(:disabled)');
    if (buttons === undefined || buttons.length === 0) return;
    buttons[(index + buttons.length) % buttons.length]?.focus();
  };

  const handleKey = (event: KeyboardEvent<HTMLDivElement>): void => {
    const buttons = Array.from(grid.current?.querySelectorAll<HTMLButtonElement>('button:not(:disabled)') ?? []);
    const index = buttons.indexOf(document.activeElement as HTMLButtonElement);
    const columns = columnsOf(grid.current);
    const move: Record<string, number> = { ArrowRight: 1, ArrowLeft: -1, ArrowDown: columns, ArrowUp: -columns };

    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onClose(true);
    } else if (event.key === 'Tab') {
      onClose(false);
    } else if (event.key === 'Home') {
      event.preventDefault();
      focusAt(0);
    } else if (event.key === 'End') {
      event.preventDefault();
      focusAt(buttons.length - 1);
    } else if (move[event.key] !== undefined && index >= 0) {
      event.preventDefault();
      focusAt(index + (move[event.key] ?? 0));
    }
  };

  return (
    <div
      className="ecr-period-pop"
      ref={pop}
      role="dialog"
      aria-label={t('period.choose')}
      data-testid="period-grid"
      onKeyDown={handleKey}
    >
      <div className="ecr-period-pop-title">{t('period.gridTitle', { year: String(year) })}</div>
      <div className="ecr-period-months" ref={grid}>
        {keys.map((key) => {
          const summary = states?.get(key);
          const full = formatPeriodKey(key, periodKind);
          const name = perYear === 12 ? formatMonthName(key % 100) : full;

          return (
            <button
              key={key}
              type="button"
              aria-current={key === value ? 'true' : 'false'}
              disabled={allowed !== undefined && !allowed.has(key)}
              aria-label={summary === undefined ? full : `${full}, ${periodStateText(summary)}`}
              title={summary === undefined ? undefined : periodStateText(summary)}
              onClick={() => onPick(key)}
              data-period-key={key}
            >
              <span>{name}</span>
              {summary !== undefined && <PeriodStateIcon state={summary.state} />}
            </button>
          );
        })}
      </div>
    </div>
  );
}
