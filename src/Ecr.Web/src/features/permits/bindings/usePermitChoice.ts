import { useState } from 'react';
import type { ComboboxData, OptionsFilter } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useQuery } from '@tanstack/react-query';
import { keepPartOption } from '@/shared/ui/listPart';
import { isTruncated, truncatedOption, TruncatedOptionValue } from '@/shared/ui/truncatedOption';
import { listPermits } from '../api/permitsApi';

type PermitItem = Awaited<ReturnType<typeof listPermits>>['items'][number];

const labelOf = (permit: PermitItem): string => `${permit.number}${permit.location ? ` · ${permit.location}` : ''}`;

/**
 * Permits of a type for a searchable select. The first page is searched here; when there are more, also on the server, because the
 * permit a person types may be behind the page. The last item says when the list is a part.
 */
export function usePermitChoice(
  type: string | null,
  value: string | null,
): {
  readonly data: ComboboxData;
  readonly searchable: true;
  readonly searchValue: string;
  readonly onSearchChange: (text: string) => void;
  readonly filter: OptionsFilter;
} {
  const [search, setSearch] = useState('');
  const [kept, setKept] = useState<{ readonly id: string; readonly label: string } | null>(null);
  const first = useQuery({
    queryKey: ['permits', 'by-type', type],
    queryFn: () => listPermits({ type: type ?? '' }),
    enabled: type !== null,
  });

  const typed = search.trim();
  const [term] = useDebouncedValue(typed, 300);
  // The field shows the name of the chosen permit: that is not a search.
  const searching = isTruncated(first.data) && term !== '' && term === typed && !(kept?.id === value && kept.label === term);
  const found = useQuery({
    queryKey: ['permits', 'by-type', type, term],
    queryFn: () => listPermits({ type: type ?? '', q: term }),
    enabled: searching,
  });
  const answer = searching ? found.data : undefined;

  const options = new Map((answer ?? first.data)?.items.map((permit) => [String(permit.id), labelOf(permit)]));
  const matches = new Set(options.keys());
  // The chosen permit may come from a search that is over: it stays, or the field would be empty.
  const chosen = [...(first.data?.items ?? []), ...(found.data?.items ?? [])].find((permit) => String(permit.id) === value);
  if (chosen !== undefined && kept?.id !== value) setKept({ id: String(chosen.id), label: labelOf(chosen) });
  if (kept !== null && kept.id === value) options.set(kept.id, kept.label);

  const filter: OptionsFilter = (input) =>
    answer === undefined || input.search.trim() === ''
      ? keepPartOption(input)
      : input.options.filter((option) => 'value' in option && (matches.has(option.value) || option.value === TruncatedOptionValue));

  return {
    data: [...[...options].map(([id, label]) => ({ value: id, label })), ...truncatedOption(answer ?? first.data)],
    searchable: true,
    searchValue: search,
    onSearchChange: setSearch,
    filter,
  };
}
