import type { components } from '@/api/schema';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { TruncatedOptionValue } from './truncatedOption';

/** The server says that a list is a part: how many are shown, how many there are (`null` - more, not counted). */
export type ListPart = components['schemas']['ListPart'];

/**
 * The one line about a list that is a part; `null` when the list is whole.
 *
 * `narrow` - the person can find the rest by typing in the same place.
 */
export function listPartText(part: ListPart | null | undefined, narrow = false): string | null {
  if (part === null || part === undefined) return null;

  const shown = formatNumber(part.shown);
  const text =
    part.total === null || part.total === undefined
      ? t('common.shownSoFar', { shown })
      : t('common.listPart', { shown, total: formatNumber(part.total) });

  return narrow ? `${text} ${t('common.listPartNarrow')}` : text;
}

/** The same line as the last item of a select, which cannot be chosen; empty when the list is whole. */
export function listPartOption(part: ListPart | null | undefined): { value: string; label: string; disabled: true }[] {
  const label = listPartText(part, true);

  return label === null ? [] : [{ value: TruncatedOptionValue, label, disabled: true }];
}
