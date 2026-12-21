import type { JSX } from 'react';
import { formatDateTime24 } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { zoneClock } from '@/shared/siteMoment';
import { zoneCityName } from './zoneCityName';

/**
 * Tooltip for the record time: the exact ISO value and, when the site time zone is known, the site time as well
 * («Site time (Atyrau): Nov 24, 2026, 21:12»). Zone unknown or the string did not parse — ISO only.
 */
export function auditTimeTitle(value: string, zone: string | null | undefined): string {
  if (zone === null || zone === undefined || zone === '') return value;

  // ⚠ The zone comes from the SERVER: an `Intl` zone unknown to the browser → UTC (`zoneClock`), not a `RangeError` mid-render.
  const formattable = zoneClock(zone).resolvedOptions().timeZone;
  const site = formatDateTime24(value, formattable);
  if (site === '') return value;

  return `${value}\n${t('audit.siteTime', { zone: zoneCityName(zone), time: site })}`;
}

/**
 * Audit journal record time — in the READER's zone, on one line, 24-hour format (✎ P-1124-4, human's word 24.11:
 * «show it in local time»).
 *
 * ⛔ What it was (debt-1110, fd11fb13b): the security and «Reopen» journals printed time in the SITE zone with no marker
 * — a person's action at 18:12 Kyiv time stood as «9:12 PM», and the date wrapped onto three lines. Now the local time is shown, and
 * the site zone stays in the tooltip (`title`), next to the exact ISO: the journal is evidence, and nothing is lost.
 *
 * ⚠ Audit journals only. Deadlines, period bounds and lock dates stay in the site zone (`siteMoment`).
 */
export function AuditChangedAt({ value, zone }: { value: string; zone?: string | null | undefined }): JSX.Element {
  const shown = formatDateTime24(value);

  // An unparsed string — as is (same principle as in `Timestamp`): a corrupted value is not hidden behind a dash.
  if (shown === '') {
    return (
      <span data-timestamp="unparsed" data-audit-time="">
        {value}
      </span>
    );
  }

  return (
    <time
      dateTime={value}
      title={auditTimeTitle(value, zone)}
      data-timestamp="ok"
      data-audit-time=""
      data-site-zone={zone ?? undefined}
    >
      {shown}
    </time>
  );
}
