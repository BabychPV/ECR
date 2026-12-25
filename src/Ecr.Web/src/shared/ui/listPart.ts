import type { ComboboxItem, ComboboxParsedItem, OptionsFilter } from '@mantine/core';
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

/** Local search in a select that never hides the line about a part: the person needs it exactly when nothing fits. */
export const keepPartOption: OptionsFilter = ({ options, search }) => {
  const wanted = search.trim().toLowerCase();
  const fits = (item: ComboboxItem): boolean => item.value === TruncatedOptionValue || item.label.toLowerCase().includes(wanted);

  return options
    .map((option): ComboboxParsedItem => ('group' in option ? { ...option, items: option.items.filter(fits) } : option))
    .filter((option) => ('group' in option ? option.items.length > 0 : fits(option)));
};

/** Local search in a select with a flat list that draws no more than `limit` items and says so in the last one. */
export function partFilter(limit: number): OptionsFilter {
  return (input) => {
    const found = keepPartOption(input);

    return found.length > limit
      ? [...found.slice(0, limit), ...listPartOption({ shown: limit, total: found.length })]
      : found;
  };
}
