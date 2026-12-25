import { useMemo, useState } from 'react';
import type { OptionsFilter } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import type { RegistryRow } from '@/features/registries/rows/api';
import { keepPartOption } from '@/shared/ui/listPart';
import { isTruncated, truncatedOption, TruncatedOptionValue } from '@/shared/ui/truncatedOption';
import { lookupLabel, LookupWholePage, useLookupOptions } from './data';

/**
 * Entries of a registry for a searchable select. A registry that fits into one page is searched here; a longer one also on the
 * server, because the entry a person types may be behind the page. The last item says when the list is a part.
 */
export function useRegistryChoice(
  code: string | null,
  asOf: string | null,
  value: string,
  valueOf: (row: RegistryRow) => string,
) {
  const [search, setSearch] = useState('');
  // The chosen entry may come from a search: it stays among the options when that search is over.
  const [picked, setPicked] = useState<RegistryRow | null>(null);
  const all = useLookupOptions(code, '', asOf, LookupWholePage);
  const wide = isTruncated(all.data);

  const typed = search.trim();
  const [term] = useDebouncedValue(typed, 300);
  // The field shows the name of the chosen entry: that is not a search.
  const chosen = [...(picked === null ? [] : [picked]), ...(all.data?.items ?? [])].find((row) => valueOf(row) === value);
  const searching = wide && term !== '' && term === typed && !(chosen !== undefined && lookupLabel(chosen) === term);
  const found = useLookupOptions(searching ? code : null, term, asOf, LookupWholePage);
  const answer = searching ? found.data : undefined;

  const rows = useMemo(() => {
    const byValue = new Map<string, RegistryRow>();
    for (const row of [...(all.data?.items ?? []), ...(found.data?.items ?? []), ...(picked === null ? [] : [picked])]) {
      if (!byValue.has(valueOf(row))) byValue.set(valueOf(row), row);
    }

    return byValue;
  }, [all.data, found.data, picked, valueOf]);

  const filter: OptionsFilter = (input) => {
    // Mantine gives an empty text when the field shows the chosen entry.
    if (answer === undefined || input.search.trim() === '') return keepPartOption(input);
    const matches = new Set(answer.items.map(valueOf));

    return input.options.filter((option) => 'value' in option && (matches.has(option.value) || option.value === TruncatedOptionValue));
  };

  // Outside a search only the first page and the chosen entry are offered, in the order of the registry.
  const offered = [...rows.entries()].filter(
    ([key, row]) => answer !== undefined || key === value || (all.data?.items.includes(row) ?? false),
  );

  return {
    all,
    options: offered.map(([key, row]) => ({ value: key, label: lookupLabel(row) })),
    part: truncatedOption(answer ?? all.data),
    rowOf: (key: string): RegistryRow | undefined => rows.get(key),
    /** To be called with the chosen value before it is handed on. */
    keep: (key: string): void => setPicked(rows.get(key) ?? null),
    search: { searchable: true, searchValue: search, onSearchChange: setSearch, filter } as const,
  };
}

export const codeOf = (row: RegistryRow): string => row.code;
export const idOf = (row: RegistryRow): string => String(row.id);
