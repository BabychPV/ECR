import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';

/** A list read through all pages (`fetchAllPages`): `nextCursor` is not `null` — the safety limit was hit. */
export interface ReadList {
  readonly items: readonly unknown[];
  readonly nextCursor?: string | null | undefined;
}

/** Value of the note item in a select; the user cannot choose it (`disabled`). */
export const TruncatedOptionValue = '__list-truncated__';

/** Whether the list was read only up to the safety limit. */
export function isTruncated(list: ReadList | undefined): list is ReadList {
  return list !== undefined && (list.nextCursor ?? null) !== null;
}

/**
 * "Showing first N; there is more" as the last INACTIVE item of a dropdown list (PSS-19c, review L4): the user sees the
 * note exactly where they look for an item. Empty if the list is complete.
 *
 * ⚠ A separate `.ts` without components (review L10, M3): the journal author selection (`authorOptions`) lives on the
 * `AuditPage` route near the `D-132` budget boundary, and there is no reason to pull `Text` into it just for a caption line.
 */
export function truncatedOption(list: ReadList | undefined): { value: string; label: string; disabled: true }[] {
  if (!isTruncated(list)) return [];

  return [
    {
      value: TruncatedOptionValue,
      label: t('common.shownSoFar', { shown: formatNumber(list.items.length) }),
      disabled: true,
    },
  ];
}
