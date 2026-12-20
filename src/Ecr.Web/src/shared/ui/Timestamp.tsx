import type { JSX } from 'react';
import { formatDate, formatDateTime } from '@/shared/format';

/**
 * A point in time on screen (`D15-09`).
 *
 * ⛔ **Why this is a component and not an in-place `formatDateTime()` call.** The module
 * `shared/format` has existed from the start, tested — and as of 2026-09-19 had
 * NO product consumer: all seventeen places where a date from the server
 * reaches the screen printed the raw ISO string (`2026-09-19T18:51:58.275`).
 * So the mere existence of the function turned out to be not enough; the same already happened
 * with statuses, until `StatusBadge` appeared.
 *
 * ⛔ **Precision is not lost.** The main argument for raw ISO is recorded in
 * `JobsPage` («the same raw ISO as in the audit log»), and it is valid:
 * the audit log is evidence, and evidence must be unambiguous and suitable for
 * copying. So the visible text is readable, while the EXACT value stays in
 * the markup: `<time dateTime="…">` — the standard's machine-readable field, plus
 * `title` for hover. Nothing disappears, only what the eye sees changes.
 *
 * ⚠ `<time>`, not `<span title>`: screen readers voice the `title` attribute
 * inconsistently, while `dateTime` is part of the element's semantics, and it is visible in the DOM
 * without hovering (i.e. in a test too, and when copying markup).
 */
interface TimestampProps {
  /** A moment as the server returned it (ISO string), or `null`. */
  readonly value: string | null | undefined;

  /**
   * Show only the date, without the hour.
   *
   * ⚠ For fields that the SERVER returns as a calendar date (`validFrom`,
   * `effectiveFrom`, `startsAt`): showing an hour in them would mean
   * attributing to it a precision that the data does not have.
   */
  readonly dateOnly?: boolean | undefined;

  /**
   * What to show when there is no moment.
   *
   * ⚠ The default is a dash, not emptiness: an empty table cell reads
   * two ways («none» or «did not load»), and this was already caught separately on
   * `DocumentsPage` (UI-walkthrough F6).
   */
  readonly fallback?: string | undefined;

  /**
   * Show SECONDS.
   *
   * ⛔ Introduced not «just in case». The default is `timeStyle: 'short'`, i.e.
   * without seconds, and for «when the job started» or «when the application came up»
   * that is enough. But there are columns where the second is the very essence of the data: telemetry
   * timestamps in the mapping view (`MappingRows`) differ from each other
   * precisely by seconds, and without them two different measurements look the same. Show
   * treating them the same would hide exactly what people look at this table for.
   *
   * ⚠ Do not enable where seconds add nothing: extra precision on screen
   * reads as importance and forces people to study a number that carries no meaning.
   */
  readonly precise?: boolean | undefined;
}

/** A point in time: readable on screen, exact in the markup. */
export function Timestamp({
  value,
  dateOnly = false,
  fallback = '—',
  precise = false,
}: TimestampProps): JSX.Element {
  if (value === null || value === undefined || value === '') {
    return <span data-timestamp="none">{fallback}</span>;
  }

  const shown = dateOnly
    ? formatDate(value)
    : formatDateTime(value, precise ? { dateStyle: 'medium', timeStyle: 'medium' } : undefined);

  /*
   * ⛔ An unparsed string is shown AS IS, not as a dash and not as empty.
   * `formatDate` returns an empty string (`Nothing`) for such input, and hiding that
   * behind a dash would make a corrupted server value look exactly
   * like a missing one. If the raw value is visible, it is also visible that something is wrong with it.
   */
  if (shown === '') {
    return <span data-timestamp="unparsed">{value}</span>;
  }

  return (
    <time dateTime={value} title={value} data-timestamp="ok">
      {shown}
    </time>
  );
}
