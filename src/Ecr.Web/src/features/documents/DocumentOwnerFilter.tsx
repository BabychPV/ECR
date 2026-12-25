import { useState, type JSX } from 'react';
import { Group, Select, Text, type ComboboxData } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { keepPartOption, listPartOption } from '@/shared/ui/listPart';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { listDocumentOwners } from './documentListApi';
import type { OwnerFilterValue } from './documentListFilters';

interface DocumentOwnerFilterProps {
  /** The selected person (`owner=` in the address); `null` — not selected. */
  readonly owner: number | null;

  /** "Only mine" (`mine=true`). */
  readonly mine: boolean;

  readonly onChange: (next: OwnerFilterValue) => void;

  /** The same project and period as in the list: the choice counts people among the same documents. */
  readonly projectId: number | null;
  readonly periodKey: number | null;

  /**
   * Name of the selected person from the already loaded list page (a row where `ownerUserId` = `owner`). If present — the field label
   * is ready without a request; if not (a link with `owner=` to an empty page) — the field reads the list of people itself.
   */
  readonly ownerName?: string | undefined;
}

/** Values of items that are not people; a person is their `userId` as a string. */
const AllValue = 'all';
const MineValue = 'mine';

/**
 * ✎ D-450 (human decision 24.10): the list filter "Owner" — "All", "Only mine", then people with document counts.
 *
 * ⚠ `Select` with search, not `NativeSelect`: there are dozens of people, and they must be searched by name. The list of people
 * is read only when the list is OPENED (`onDropdownOpen`), not on opening the page: most list openings
 * do not use the filter by person, and the request is an aggregate over all visible documents.
 *
 * ⚠ The server returns up to 50 people (by document count); what is typed in search goes to the server as `q` after a pause, so a
 * person outside the first fifty is found too. Typed text equal to the label of the selected item is not a search (Mantine
 * puts the label into the field after selection).
 *
 * ⛔ People come only from the server response, with the same visibility boundary as the list: the client does not assemble them from the page
 * rows (not all documents are there) and does not invent them.
 */
export function DocumentOwnerFilter({
  owner,
  mine,
  onChange,
  projectId,
  periodKey,
  ownerName,
}: DocumentOwnerFilterProps): JSX.Element {
  const [requested, setRequested] = useState(false);
  const [search, setSearch] = useState('');

  const value = owner !== null ? String(owner) : mine ? MineValue : AllValue;

  // Label of the selected person: from the list page, otherwise from the server response (below).
  const people = useQuery({
    queryKey: ['documents', 'owners', projectId, periodKey, ''],
    queryFn: () => listDocumentOwners({ projectId, periodKey, q: '' }),
    enabled: requested || (owner !== null && ownerName === undefined),
    staleTime: 30_000,
  });

  const selectedLabel =
    owner === null
      ? value === MineValue
        ? t('documents.filterMine')
        : t('documents.ownersAll')
      : (ownerName ?? people.data?.items.find((person) => person.userId === owner)?.displayName ?? t('documents.ownerSelected'));

  const typed = search.trim() === selectedLabel ? '' : search.trim();
  const appliedSearch = useDebouncedFilter(typed);
  const found = useQuery({
    queryKey: ['documents', 'owners', projectId, periodKey, appliedSearch],
    queryFn: () => listDocumentOwners({ projectId, periodKey, q: appliedSearch }),
    enabled: requested && appliedSearch !== '',
    staleTime: 30_000,
  });

  const answer = appliedSearch !== '' ? (found.data ?? people.data) : people.data;
  const list = answer?.items;
  const counts = new Map((list ?? []).map((person) => [String(person.userId), person.documentCount]));
  const items = (list ?? []).map((person) => ({ value: String(person.userId), label: person.displayName }));

  // The selected person stays in the list even when not among those found: otherwise the field would lose its label.
  if (owner !== null && !items.some((item) => item.value === String(owner))) {
    items.unshift({ value: String(owner), label: selectedLabel });
  }

  const data: ComboboxData = [
    { value: AllValue, label: t('documents.ownersAll') },
    { value: MineValue, label: t('documents.filterMine') },
    ...(items.length > 0 ? [{ group: t('documents.ownerPeople'), items: [...items, ...listPartOption(answer?.part)] }] : []),
  ];

  const loading = requested && (people.isPending || (appliedSearch !== '' && found.isPending));
  const failed = people.error !== null || found.error !== null;

  return (
    <Select
      size="xs"
      miw={220}
      label={t('documents.owner')}
      placeholder={t('documents.ownerSearch')}
      data={data}
      value={value}
      searchable
      filter={keepPartOption}
      searchValue={search}
      onSearchChange={setSearch}
      allowDeselect={false}
      // ⚠ The server has already narrowed the list by `q`; Mantine’s local filter stays for the first fifty before a pause in typing.
      onDropdownOpen={() => {
        setRequested(true);
      }}
      onChange={(next) => {
        if (next === null || next === AllValue) onChange('all');
        else if (next === MineValue) onChange('mine');
        else onChange(Number(next));
      }}
      nothingFoundMessage={
        loading ? t('documents.ownerLoading') : failed ? t('documents.ownerLoadFailed') : t('documents.ownerNothingFound')
      }
      renderOption={({ option }) => {
        const count = counts.get(option.value);
        return (
          <Group gap="xs" justify="space-between" wrap="nowrap" w="100%">
            <Text size="xs" truncate="end">
              {option.label}
            </Text>
            {count !== undefined && (
              <Text size="xs" c="dimmed" style={{ flexShrink: 0 }}>
                {t('documents.ownerCount', { count })}
              </Text>
            )}
          </Group>
        );
      }}
      comboboxProps={{ width: 280, position: 'bottom-start' }}
      data-owner-filter={value}
    />
  );
}
