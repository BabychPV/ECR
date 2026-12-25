import { useMemo, useRef } from 'react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { CellChangePage, DocumentPage } from '@/api/types';
import type { components } from '@/api/schema';
import { localized } from '@/shared/i18n/localized';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { cellChangeColumnsQuery } from '@/features/audit/api';

/*
 * audit-filters-live D2/D3/D4: the «Document», «Column» and «By user» filters of the change journal — by SELECT from what a person sees
 * on screen (document name/code, column label, name with login), not by an internal number.
 * ⛔ Live pass 25.11: «P1-V9-0001» in the Document field silently became `190001` (→ «Document not found»), «M10» in Column —
 * `10` (→ a false «No changes in this window»). Here free text only SEARCHES among the options; the value is always the Id
 * of the selected option, and the address keeps the Id (links to colleagues do not change).
 * ⚠ Without importing `features/documents/api.ts`: the `AuditPage` route is near the D-132 budget limit.
 */

type CellChange = CellChangePage['items'][number];

/** A Mantine `Select` option. */
export interface FilterOption {
  readonly value: string;
  readonly label: string;
}

/**
 * ✎ audit-filters-followup AC-11: the label of an item a person has just SELECTED from the list. After the selection the journal
 * reloads with the new filter, and pages with this item are momentarily absent — the field would show #id (live pass
 * 26.11: «#110545» for a second). The label of the selected item stays while it is selected.
 */
export function pickedLabel(picked: FilterOption | null, selected: number): string | null {
  return picked !== null && picked.value === String(selected) && picked.label.length > 0 ? picked.label : null;
}

/** Document label as seen in «Documents»: name · code; without a name — the code. */
export function documentOptionLabel(name: string, businessKey: string | null | undefined): string {
  const key = businessKey ?? '';
  if (name.length === 0) return key;
  return key.length === 0 || key === name ? name : `${name} · ${key}`;
}

/**
 * «Document» options: server-side search by name/code (the same `q` as in «Documents»), plus documents already visible
 * in the journal, plus the selected one (so that a field with `?documentId=` shows the name, not emptiness).
 */
export function useDocumentOptions(
  search: string,
  seen: readonly CellChange[] | undefined,
  selected: number | null,
  picked: FilterOption | null = null,
): FilterOption[] {
  // Labels already encountered: the selected document keeps its name even when the search (field text = label) no
  // longer returns it.
  const known = useRef(new Map<number, string>());
  const typed = search.trim();
  // ⚠ Without search — only when the field holds the label of the SELECTED document (Mantine puts it into the field after selection); the same
  // text typed before selection (a document without a name: label = code) searches (stand e2e 26.11).
  const q = selected !== null && known.current.get(selected) === typed ? '' : typed;
  const found = useQuery({
    queryKey: ['audit-document-options', q],
    queryFn: () => {
      const query = new URLSearchParams({ limit: '20' });
      if (q.length > 0) query.set('q', q);
      return apiFetch<DocumentPage>(`/api/v1/documents?${query.toString()}`);
    },
    staleTime: 60_000,
    retry: false,
  });

  return useMemo(() => {
    const names = known.current;

    for (const item of seen ?? []) {
      if (!names.has(item.documentId) && (item.documentBusinessKey ?? null) !== null) {
        names.set(item.documentId, documentOptionLabel(localized(item.documentNameL10n), item.documentBusinessKey));
      }
    }

    for (const doc of found.data?.items ?? []) {
      names.set(doc.id, documentOptionLabel(localized(doc.nameL10n ?? null), doc.businessKey));
    }

    const shown = new Map(names);
    if (selected !== null && !shown.has(selected)) shown.set(selected, pickedLabel(picked, selected) ?? `#${String(selected)}`);

    return [
      ...[...shown.entries()].sort((a, b) => a[1].localeCompare(b[1])).map(([id, label]) => ({ value: String(id), label })),
      ...truncatedOption(found.data),
    ];
  }, [seen, found.data, selected, picked]);
}

/** ✎ AC-8: a column changed in the document in the window, from the server (`GET /audit/cells/columns`). */
export type ChangedColumn = components['schemas']['CellChangeColumnView'];

/** Column label fields — shared by the journal row and the column from `GET /audit/cells/columns`. */
type ColumnLabelSource = Pick<
  CellChange,
  'columnDefId' | 'columnCode' | 'columnHeaderL10n' | 'sheetCode' | 'sheetNameL10n' | 'tableCode' | 'tableNameL10n'
>;

/**
 * ✎ AC-8: columns of the SELECTED document changed in the window — from the server, not only from the loaded journal pages (a column
 * whose changes lay on the tenth page was missing from the list). Read bounds are applied by the server.
 */
export function useChangedColumns(
  from: string,
  to: string,
  documentId: number | null,
  enabled = true,
): readonly ChangedColumn[] | undefined {
  const query = documentId === null ? '' : cellChangeColumnsQuery(from, to, documentId);
  const found = useQuery({
    queryKey: ['audit-cell-columns', query],
    queryFn: () => apiFetch<ChangedColumn[]>(`/api/v1/audit/cells/columns?${query}`),
    enabled: enabled && documentId !== null,
    staleTime: 60_000,
    retry: false,
  });

  return documentId === null || !Array.isArray(found.data) ? undefined : found.data;
}

/** Column label: sheet / table / heading (code) — the column code (`M10`) repeats in every table. */
export function columnOptionLabel(change: ColumnLabelSource): string {
  const header = localized(change.columnHeaderL10n);
  const code = change.columnCode ?? '';
  const column = header.length > 0 ? (code.length > 0 ? `${header} (${code})` : header) : code;
  const sheet = localized(change.sheetNameL10n) || (change.sheetCode ?? '');
  const table = localized(change.tableNameL10n) || (change.tableCode ?? '');

  return [sheet, table, column].filter((part) => part.length > 0).join(' / ') || `#${String(change.columnDefId)}`;
}

/**
 * «Column» options: columns of the SELECTED document changed in the window (✎ AC-8: from the server — `changed`; plus the rows of already
 * loaded pages while the list is on its way), and the selected one.
 * ⚠ A column with no changes in the window would give «No changes» — so it is not in the list; rows of other documents are not taken.
 */
export function columnOptions(
  items: readonly CellChange[] | undefined,
  documentId: number | null,
  selected: number | null,
  picked: FilterOption | null = null,
  changed: readonly ChangedColumn[] | undefined = undefined,
): FilterOption[] {
  const names = new Map<number, string>();

  for (const column of documentId === null ? [] : (changed ?? [])) {
    names.set(column.columnDefId, columnOptionLabel(column));
  }

  // ✎ AC-14: the list from the server is already folded by lineage (one column — one item). A journal row with the Id of an old template
  // version (before the project transfer) would have the same label and would double the item, so a row whose label is already among
  // the server items adds no new item.
  const serverLabels = new Set(names.values());
  for (const item of items ?? []) {
    if (
      documentId !== null &&
      item.documentId === documentId &&
      !names.has(item.columnDefId) &&
      !serverLabels.has(columnOptionLabel(item))
    ) {
      names.set(item.columnDefId, columnOptionLabel(item));
    }
  }

  if (selected !== null && !names.has(selected)) names.set(selected, pickedLabel(picked, selected) ?? `#${String(selected)}`);

  return [...names.entries()]
    .sort((a, b) => a[1].localeCompare(b[1]))
    .map(([id, label]) => ({ value: String(id), label }));
}

/**
 * D4: identical names in «By user» are told apart by login in parentheses (✎ AC-7: the login is provided by `GET /audit/authors` precisely for
 * identical names; also the users list under `Security.ManageUsers`), otherwise by the number `#id`. Unique names — as they were.
 */
export function disambiguateNames(
  options: readonly FilterOption[],
  logins: ReadonlyMap<number, string>,
): FilterOption[] {
  const counts = new Map<string, number>();
  for (const option of options) counts.set(option.label, (counts.get(option.label) ?? 0) + 1);

  return options.map((option) => {
    if ((counts.get(option.label) ?? 0) < 2) return option;
    const login = logins.get(Number(option.value));
    return { ...option, label: `${option.label} (${login ?? `#${option.value}`})` };
  });
}
