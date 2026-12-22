import { useMemo, useState, type JSX } from 'react';
import { Select } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import type { ColumnDefSearchResultDto } from '@/api/types';
import { listPartOption } from '@/shared/ui/listPart';
import { apiFetch } from '@/api/client';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';

/** Delay between the last keystroke and the search request. */
const ColumnSearchDebounceMs = 300;

/** How many columns we ask the server for per request. */
const ColumnSearchLimit = 50;

/**
 * Column label in the picker: "Name (CODE) · SHEET/TABLE".
 *
 * ✎ 24.11 (UI pass of the script editor): the code in parentheses — only when the name differs from it. A column without
 * a translated title (or with a title equal to the code) gave "Agent (Agent) · …" — the same text twice.
 */
export function columnDefLabel(column: ColumnDefSearchResultDto): string {
  const header = localized(column.headerL10n).trim();
  // ⚠ The comparison is EXACT: "Emission (EMISSION)" stays — the case of the code matters for the script (`row.EMISSION`).
  const name = header === '' || header === column.code ? column.code : `${header} (${column.code})`;

  return `${name} · ${column.sheetCode}/${column.tableCode}`;
}

/**
 * Label of an already saved column from what the list row knows (L9-40): the column code
 * and (for a binding) the table code; without a code — the identifier, as in
 * the list itself.
 */
export function savedColumnLabel(
  columnDefId: number,
  columnCode: string | null | undefined,
  tableCode?: string | null,
): string {
  const column = columnCode ?? String(columnDefId);

  return tableCode === null || tableCode === undefined ? column : `${column} · ${tableCode}`;
}

interface ColumnDefPickerProps {
  readonly label: string;
  readonly description: string;
  readonly disabled: boolean;

  /** The selected column; `0` — not selected yet. */
  readonly value: number;
  readonly onChange: (columnDefId: number) => void;

  /**
   * Label of the selected column when it is not among the found ones (`savedColumnLabel`).
   *
   * ⛔ L9-40: when editing a saved row `value` is the column identifier, and
   * among the first `ColumnSearchLimit` of a typical search it is almost never there;
   * without an option with such a `value` Mantine showed an EMPTY field, as if no column
   * were selected.
   */
  readonly currentLabel?: string | undefined;
}

/**
 * Column picker for a binding and for a required input of a methodology — by search on the
 * SERVER (F-03, fourth UX round).
 *
 * ⛔ Until then the list was loaded ONCE (`limit=200`) and filtered in the browser:
 * on the stand there are 5991 columns, and the needed one (`EMISSION`) simply did not
 * make it into the first 200 — the binding could not be made from the interface. Now every
 * typed text (after the pause `ColumnSearchDebounceMs`) goes to
 * `GET /column-defs/search?q=…`, and the server filters in SQL before the limit.
 *
 * ⚠ F-28: the request lives in THIS component, and it is mounted only in an open
 * dialog. Before, the search went from the panel itself — every time, even for a publisher without
 * `Template.View`, and every page open left a `403` in the console.
 *
 * ⚠ The Mantine filter is disabled (`filter` returns everything): the list was already filtered by the
 * server, and a second, client-side filter by a different rule (label instead of code and
 * translations) would hide part of what was found.
 */
export function ColumnDefPicker({
  label,
  description,
  disabled,
  value,
  onChange,
  currentLabel,
}: ColumnDefPickerProps): JSX.Element {
  const [search, setSearch] = useState('');
  const [selected, setSelected] = useState<ColumnDefSearchResultDto | null>(null);

  // ⚠ After selection Mantine puts the LABEL of the selected column into the search field. Searching
  // by it on the server is not allowed — the label is composed by the client and matches neither the
  // code nor the title; then the list shows the typical set.
  const selectedLabel = selected === null ? null : columnDefLabel(selected);
  const typed = search === selectedLabel ? '' : search.trim();
  const [query] = useDebouncedValue(typed, ColumnSearchDebounceMs);

  const columns = useQuery({
    queryKey: ['column-defs-search', query],
    queryFn: () =>
      apiFetch<components['schemas']['ColumnDefSearchResponse']>(
        `/api/v1/column-defs/search?q=${encodeURIComponent(query)}&limit=${String(ColumnSearchLimit)}`,
      ),
    staleTime: 60 * 1000,
    placeholderData: keepPreviousData,
  });

  const options = useMemo(() => {
    const found = columns.data?.items ?? [];
    const all = selected !== null && !found.some((c) => c.id === selected.id) ? [selected, ...found] : found;

    const mapped = all.map((column) => ({ value: String(column.id), label: columnDefLabel(column) }));

    const known =
      value !== 0 && currentLabel !== undefined && !all.some((c) => c.id === value)
        ? [{ value: String(value), label: currentLabel }, ...mapped]
        : mapped;

    return [...known, ...listPartOption(columns.data?.part)];
  }, [columns.data, selected, value, currentLabel]);

  if (columns.error !== null && columns.error !== undefined) {
    return <ErrorAlert error={columns.error} onRetry={() => void columns.refetch()} />;
  }

  return (
    <Select
      label={label}
      description={description}
      searchable
      // ⛔ Enter on a highlighted current value does not clear it (by default Mantine clears it).
      allowDeselect={false}
      disabled={disabled}
      value={value === 0 ? null : String(value)}
      data={options}
      filter={({ options: all }) => all}
      searchValue={search}
      onSearchChange={setSearch}
      nothingFoundMessage={columns.isFetching ? t('common.loading') : t('methodologies.columnNotFound')}
      onChange={(next) => {
        const column = (columns.data?.items ?? []).find((c) => String(c.id) === next) ?? null;
        setSelected(column ?? (next === null ? null : selected));
        onChange(next === null ? 0 : Number(next));
      }}
    />
  );
}
