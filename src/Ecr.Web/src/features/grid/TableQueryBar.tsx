import { memo, useCallback, useEffect, useMemo, useRef, useState, type JSX, type KeyboardEvent as ReactKeyboardEvent, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { Button, Checkbox, Group, NativeSelect, Popover, Stack, Text, TextInput, VisuallyHidden } from '@mantine/core';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { showApiError } from '@/shared/ui/notify';
import type { ColumnDistinctDto } from './paging/serverQuery';
import {
  facetValues,
  facetValuesSteps,
  filterKindOf,
  isDataRow,
  operatorsOffered,
  type FacetValue,
  type FilterOp,
  type QueryContext,
  type QueryFilter,
  type TableQuery,
} from './tableQuery';
import { FilterButtonFace } from './FilterButtonFace';
import { columnTitles, titleText } from './columnTitle';
import { NameOnItsWay } from './LookupCellEditor';
import { SyncRows } from './useTableQueryView';
import { runSliced } from './slicedWork';
import { isFilterShortcut, takeEarlyShortcut, type EarlyFilterShortcut } from './filterShortcut';
import './tableQueryBar.css';

export interface TableQueryBarProps {
  /** The slice WITHOUT the query (column metadata is already loaded — no new requests). */
  readonly slice: TableSliceDto;
  readonly query: TableQuery;
  readonly onChange: (next: TableQuery) => void;
  readonly shown: number;
  readonly total: number;
  /** The query is being worked out: after `SlowMs` a progress line with «Cancel» stands in the place of the numbers. */
  readonly busy?: boolean;
  /** «Cancel» or Esc while busy: back to the query the grid still shows. */
  readonly onCancel?: () => void;
  /** How many shown rows no longer match the conditions after edits. */
  readonly staleCount: number;
  readonly onRefresh: () => void;
  /** Esc in the bar returns focus to the grid. */
  readonly onEscape: () => void;
  /** Value sources (pending edits, lookup labels) — the same the grid shows. */
  readonly context: QueryContext;
  /** A navigation target hidden by the filter (row label or "#N"); `null` — none. */
  readonly hiddenRow?: string | null;
  /** "Clear filter": removes the filters and goes to the hidden row. */
  readonly onShowHiddenRow?: () => void;
  readonly onDismissHiddenRow?: () => void;
  /** The server could not run the query: the grid shows every row, the conditions are kept; `onRefresh` tries again. */
  readonly failed?: boolean;
  /** The set filter list from the server: a long table has only its loaded rows here. Not set — counted from `slice`. */
  readonly loadDistinct?: ((columnCode: string, search: string, signal: AbortSignal) => Promise<ColumnDistinctDto>) | undefined;
  /** The table has rows, but the filter shows none of them. */
  readonly noMatch?: boolean;
  /**
   * Where the rows under the toolbar go (chips, «no match», «hidden row»): the button itself stands in the grid toolbar.
   * Not set — right after the button (tests of the bar alone).
   */
  readonly rowsRef?: RefObject<HTMLElement | null>;
  /** Ctrl+Shift+L pressed before this bar was there (`useEarlyFilterShortcut`). */
  readonly early?: EarlyFilterShortcut;
  /** Months of the columns of a year table: told beside names that are alike. */
  readonly months?: ReadonlyMap<string, { readonly monthNumber: number }> | undefined;
}

/** A pause in typing before the values are searched for on the server. */
const SearchPauseMs = 300;

interface Draft {
  readonly index: number; // -1 — a new condition
  readonly col: string;
  readonly op: FilterOp;
  readonly v: string;
  readonly v2: string;
  readonly vs: readonly string[];
}

/** Operator labels; literal keys so the key scanners (seed, endpoint coverage) see every one of them. */
const OpLabels: Readonly<Record<FilterOp, () => string>> = {
  eq: () => t('grid.query.op.eq'),
  ne: () => t('grid.query.op.ne'),
  lt: () => t('grid.query.op.lt'),
  le: () => t('grid.query.op.le'),
  gt: () => t('grid.query.op.gt'),
  ge: () => t('grid.query.op.ge'),
  between: () => t('grid.query.op.between'),
  contains: () => t('grid.query.op.contains'),
  equals: () => t('grid.query.op.equals'),
  startsWith: () => t('grid.query.op.startsWith'),
  in: () => t('grid.query.op.in'),
  inPeriod: () => t('grid.query.op.inPeriod'),
  empty: () => t('grid.query.op.empty'),
  notEmpty: () => t('grid.query.op.notEmpty'),
};

/** Work shorter than this is not announced: a line that flashes says nothing. */
const SlowMs = 150;

/** Whether `busy` has lasted long enough to be shown. */
function useSlow(busy: boolean): boolean {
  const [slow, setSlow] = useState(false);
  useEffect(() => {
    if (!busy) return undefined;
    const timer = setTimeout(() => setSlow(true), SlowMs);

    return () => {
      clearTimeout(timer);
      setSlow(false);
    };
  }, [busy]);

  return busy && slow;
}

const NoFacets: readonly FacetValue[] = [];

/** Values of the column with their numbers; `null` — still being counted (a long table is counted in slices): never a wrong number. */
function useFacets(slice: TableSliceDto, column: ColumnDto | undefined, query: TableQuery, context: QueryContext): readonly FacetValue[] | null {
  const long = slice.rows.length > SyncRows;
  const now = useMemo(
    () => (column === undefined ? NoFacets : long ? null : facetValues(slice, column, query, context)),
    [slice, column, query, context, long],
  );
  const [counted, setCounted] = useState<{ readonly values: readonly FacetValue[]; readonly of: readonly unknown[] } | null>(null);
  useEffect(() => {
    if (column === undefined || !long) return undefined;

    return runSliced(facetValuesSteps(slice, column, query, context), (values) => setCounted({ values, of: [slice, column, query] }));
  }, [slice, column, query, context, long]);
  if (now !== null) return now;
  const inputs = [slice, column, query];

  return counted !== null && counted.of.every((input, i) => input === inputs[i]) ? counted.values : null;
}

/** More values than this are not drawn at once: the list says how many there are, and the search goes over all of them. */
const ShownValues = 200;
/** Columns offered at once for a new condition; the line under them names how many fit the search. */
const ColumnsShown = 50;

interface ValueList {
  readonly shown: readonly { readonly value: string; readonly count: number | null; readonly label: string }[];
  /** How many of the shown ones match the search: a chosen value is shown without that too. */
  readonly matches: number;
  /** How many values match the search (all of them without one). */
  readonly total: number;
}

interface ShownList extends ValueList {
  /** There are, or were before the search, more values than the list shows. */
  readonly searchable: boolean;
}

/** What the list of values shows: the chosen ones that would not be seen otherwise, then the most frequent matches. */
function valueList(values: readonly FacetValue[], chosen: readonly string[], needle: string, labelOf: (value: string) => string): ValueList {
  const text = needle.trim().toLocaleLowerCase();
  const all = values.map((value) => ({ ...value, label: labelOf(value.value) }));
  const matches = text === '' ? all : all.filter((value) => value.label.toLocaleLowerCase().includes(text));
  const shown = matches.slice(0, ShownValues);
  const seen = new Set(shown.map((value) => value.value));
  const picked = new Set(chosen);

  return {
    shown: [...all.filter((value) => picked.has(value.value) && !seen.has(value.value)), ...shown],
    matches: shown.length,
    total: matches.length,
  };
}

/**
 * What stands for a value: of a registry or a unit - its name, «…» while it is on its way, or that it is not available; ⛔ never the identifier
 * (fx-head-preview-raw-codes). Of any other column - the value itself. `unnamed` - the server has answered and gives no name.
 */
function nameOf(column: ColumnDto, value: string, context: QueryContext, unnamed = false): string {
  const name = context.labelOf?.(column, value);
  if (column.dataType !== 'Lookup' && column.dataType !== 'Unit') return name ?? value;

  return name === undefined || (unnamed && name === NameOnItsWay) ? t('grid.nameUnknown') : name;
}

function valueText(filter: QueryFilter, column: ColumnDto | undefined, context: QueryContext): string {
  if (filter.op === 'empty' || filter.op === 'notEmpty') return '';
  if (filter.vs !== undefined) {
    return filter.vs
      .map((value) => (value === '' ? t('grid.query.emptyValue') : column === undefined ? value : nameOf(column, value, context)))
      .join(', ');
  }

  return filter.op === 'between' ? `${filter.v ?? ''} – ${filter.v2 ?? ''}` : (filter.v ?? '');
}

function TableQueryBarView(props: TableQueryBarProps): JSX.Element {
  const { slice, query, onChange, shown, total, staleCount, onRefresh, onEscape, context, hiddenRow = null, onShowHiddenRow, onDismissHiddenRow, busy = false, onCancel, failed = false, loadDistinct, noMatch = false, rowsRef, early, months } = props;
  const [draft, setDraft] = useState<Draft | null>(null);
  const [search, setSearch] = useState('');
  const addRef = useRef<HTMLButtonElement>(null);
  const columns = slice.columns;
  const byCode = useMemo(() => new Map(columns.map((column) => [column.code, column])), [columns]);
  const titles = useMemo(() => columnTitles(columns, slice.headerGroups, months), [columns, slice.headerGroups, months]);
  const titleOf = useCallback((code: string): string => titleText(titles.get(code)) || code, [titles]);
  const active = query.filters.length > 0 || query.sort.length > 0;
  // A plain effect, not a layout one: the place stands AFTER this component in the tree, so in the layout phase its ref is still
  // empty when both mount in one commit. The row's height is reserved meanwhile (`.ecr-tq-rows[data-reserved]`).
  const [rowsPlace, setRowsPlace] = useState<HTMLElement | null>(null);
  useEffect(() => setRowsPlace(rowsRef?.current ?? null), [rowsRef]);
  const slow = useSlow(busy);
  // In a table with groups the text says what is counted; group, balance and note rows are not.
  const structured = useMemo(() => slice.rows.some((row) => !isDataRow(row)), [slice]);
  const dataRows = useMemo(() => slice.rows.filter(isDataRow).length, [slice]);
  // While busy the old numbers belong to the previous query: nothing, then the progress line (a long table: the server works, the
  // rows here are not all of them, so no number). ⛔ «Not applied» never stands beside a count of matches.
  const busyText = !slow ? '' : loadDistinct === undefined ? t('grid.query.busy', { total: dataRows }) : t('grid.query.applying');
  const countText = !active || failed
    ? ''
    : busy ? busyText : structured ? t('grid.query.countData', { shown, total }) : t('grid.query.count', { shown, total });
  const onBarKeyDown = (event: ReactKeyboardEvent): void => {
    if (event.key === 'Escape' && draft === null) onEscape();
  };

  // Ctrl+Shift+L — to the filter bar (as in Excel); Esc — back to the grid.
  useEffect(() => {
    if (takeEarlyShortcut(early)) addRef.current?.focus();
    const onKey = (event: KeyboardEvent): void => {
      if (!isFilterShortcut(event)) return;
      event.preventDefault();
      if (early !== undefined) early.current = null;
      addRef.current?.focus();
    };
    document.addEventListener('keydown', onKey);

    return () => document.removeEventListener('keydown', onKey);
  }, [early]);

  // Esc cancels the work from wherever the focus is; with the editor open Esc closes the editor first.
  const editing = draft !== null;
  useEffect(() => {
    if (!busy || editing || onCancel === undefined) return undefined;
    const onKey = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape') return;
      event.preventDefault();
      event.stopPropagation();
      onCancel();
    };
    document.addEventListener('keydown', onKey, true);

    return () => document.removeEventListener('keydown', onKey, true);
  }, [busy, editing, onCancel]);

  // A column with a condition is not offered again: its condition is changed on its mark (fx-filter-list-hides-filtered-columns). A sort hides nothing.
  const { found, foundCount, taken } = useMemo(() => {
    const words = search.toLowerCase().split(/\s+/).filter((word) => word !== '');
    const filtered = new Set(query.filters.map((filter) => filter.col));
    const matches = columns.filter((column) => {
      const title = titleOf(column.code).toLowerCase();

      return words.every((word) => title.includes(word));
    });

    const free = matches.filter((column) => !filtered.has(column.code));

    return { found: free.slice(0, ColumnsShown), foundCount: free.length, taken: matches.filter((column) => filtered.has(column.code)) };
  }, [columns, search, query.filters, titleOf]);
  // Said only to a person who looks for such a column, or when no other column is left.
  const takenText =
    taken.length === 0 || (search.trim() === '' && found.length > 0)
      ? null
      : search.trim() === ''
        ? t('grid.query.allFiltered')
        : t('grid.query.alreadyFiltered', { columns: taken.slice(0, 3).map((column) => titleOf(column.code)).join(', ') + (taken.length > 3 ? ', …' : '') });

  const draftColumn = draft === null ? undefined : byCode.get(draft.col);
  const draftKind = draftColumn === undefined ? 'text' : filterKindOf(draftColumn);
  const draftOps = useMemo(() => (draftColumn === undefined ? [] : operatorsOffered(draftColumn, slice.rows, draft?.op)), [draftColumn, slice, draft?.op]);
  const listCode = draftColumn !== undefined && (draftKind === 'set' || draftKind === 'bool') ? draftColumn.code : null;
  const [served, setServed] = useState<{ readonly code: string; readonly search: string; readonly list: ColumnDistinctDto | null } | null>(null);
  // The search box stays once the list was cut, also while a search gives a short one.
  const [searchable, setSearchable] = useState<string | null>(null);
  const labels = useRef(new Map<string, string>());
  const [valueSearch, setValueSearch] = useState('');
  const wanted = valueSearch.trim();
  useEffect(() => {
    if (loadDistinct === undefined || listCode === null) return undefined;
    const abort = new AbortController();
    const ask = (): void => {
      loadDistinct(listCode, wanted, abort.signal).then(
        (list) => {
          if (abort.signal.aborted) return;
          for (const item of list.values) if (item.label != null) labels.current.set(`${listCode}:${item.value}`, item.label);
          if (list.truncated) setSearchable(listCode);
          setServed({ code: listCode, search: wanted, list });
        },
        (error: unknown) => {
          if (abort.signal.aborted) return;
          setServed({ code: listCode, search: wanted, list: null });
          showApiError(error);
        },
      );
    };
    const timer = setTimeout(ask, wanted === '' ? 0 : SearchPauseMs);

    // ⛔ An answer to an earlier text never replaces the list of a later one.
    return () => {
      clearTimeout(timer);
      abort.abort();
    };
  }, [loadDistinct, listCode, wanted]);
  const remote = served?.code === listCode ? served.list : null;
  const listing = loadDistinct !== undefined && listCode !== null && (served?.code !== listCode || served.search !== wanted);
  const facets = useFacets(slice, loadDistinct === undefined && listCode !== null ? draftColumn : undefined, query, context);
  const chosen = draft?.vs;
  // One list for both sources: values counted here from a table that is loaded whole, or served for a longer one.
  const list = useMemo((): ShownList | null => {
    if (draftColumn === undefined || chosen === undefined || listCode === null) return null;
    const labelOf = (value: string): string => (value === '' ? t('grid.query.emptyValue') : nameOf(draftColumn, value, context));
    if (loadDistinct === undefined) {
      return facets === null ? null : { ...valueList(facets, chosen, valueSearch, labelOf), searchable: facets.length > ShownValues };
    }
    // What is ticked stays in the list whatever was searched for since: it can be seen and taken off.
    const served = remote?.values ?? [];
    const text = (value: string, label?: string | null): string =>
      value === '' ? labelOf(value) : (label ?? labels.current.get(`${listCode}:${value}`) ?? nameOf(draftColumn, value, context, label === null));
    const kept = chosen.filter((value) => !served.some((item) => item.value === value));

    return {
      shown: [
        ...kept.map((value) => ({ value, count: null, label: text(value) })),
        ...served.map((item) => ({ value: item.value, count: item.count, label: text(item.value, item.label) })),
      ],
      matches: served.length,
      total: remote?.totalDistinct ?? 0,
      searchable: searchable === listCode,
    };
  }, [draftColumn, chosen, listCode, context, loadDistinct, facets, valueSearch, remote, searchable]);

  /** The chips row goes away with the last condition: focus stays on «+ Filter», not at the page start. */
  const change = (next: TableQuery): void => {
    if (next.filters.length === 0 && next.sort.length === 0) addRef.current?.focus();
    onChange(next);
  };

  const commit = (): void => {
    if (draft === null) return;
    const filter: QueryFilter =
      draftKind === 'set' || draftKind === 'bool'
        ? { col: draft.col, op: draft.op, ...(draft.op === 'in' ? { vs: draft.vs } : {}) }
        : { col: draft.col, op: draft.op, v: draft.v, ...(draft.op === 'between' ? { v2: draft.v2 } : {}) };
    const filters = draft.index < 0 ? [...query.filters, filter] : query.filters.map((item, i) => (i === draft.index ? filter : item));
    onChange({ ...query, filters });
    setDraft(null);
    setSearch('');
  };

  const startDraft = (column: ColumnDto, existing?: { filter: QueryFilter; index: number }): void => {
    setValueSearch('');
    setDraft({
      index: existing?.index ?? -1,
      col: column.code,
      op: existing?.filter.op ?? operatorsOffered(column, slice.rows)[0]!,
      v: existing?.filter.v ?? '',
      v2: existing?.filter.v2 ?? '',
      vs: existing?.filter.vs ?? [],
    });
  };

  const needsValue = draft !== null && draft.op !== 'empty' && draft.op !== 'notEmpty';

  const rows = (
    <>
      {active && (
        <div className="ecr-tq-bar" role="toolbar" aria-label={t('grid.query.toolbar')} data-table-query-bar="" aria-busy={busy} onKeyDown={onBarKeyDown}>
          {query.filters.map((filter, index) => {
            const column = byCode.get(filter.col);
            const label = `${titleOf(filter.col)} ${OpLabels[filter.op]()} ${valueText(filter, column, context)}`.trim();

            return (
              <span className="ecr-tq-chip" key={`${filter.col}:${index}`} data-tq-chip={filter.col}>
                <button
                  type="button"
                  title={label}
                  aria-label={t('grid.query.editChip', { filter: label })}
                  onClick={() => { if (column !== undefined) startDraft(column, { filter, index }); }}
                >
                  {label}
                </button>
                <button
                  type="button"
                  aria-label={t('grid.query.removeChip', { filter: label })}
                  onClick={() => change({ ...query, filters: query.filters.filter((_, i) => i !== index) })}
                >
                  ×
                </button>
              </span>
            );
          })}

          {query.sort.map((sort, index) => {
            const label = `${titleOf(sort.col)} ${sort.dir === 'asc' ? '↑' : '↓'}`;

            return (
              <span className="ecr-tq-chip" key={`s:${sort.col}`} data-tq-sort={sort.col}>
                <button type="button" title={t(sort.dir === 'asc' ? 'grid.query.sortAsc' : 'grid.query.sortDesc', { column: titleOf(sort.col) })}>
                  {t('grid.query.sortLabel')} {label}
                </button>
                <button
                  type="button"
                  aria-label={t('grid.query.removeSort', { column: titleOf(sort.col) })}
                  onClick={() => change({ ...query, sort: query.sort.filter((_, i) => i !== index) })}
                >
                  ×
                </button>
              </span>
            );
          })}

          {active && (
            <Button variant="subtle" onClick={() => change({ filters: [], sort: [] })} data-tq-clear="">
              {t('grid.query.clearAll')}
            </Button>
          )}

          {failed && (
            <span className="ecr-tq-stale" data-tq-not-applied="" title={t('grid.query.notApplied')}>
              {t('grid.query.notApplied')}{' · '}
              <button type="button" onClick={onRefresh} data-tq-retry="">{t('grid.query.retry')}</button>
            </span>
          )}

          {staleCount > 0 && (
            <span className="ecr-tq-stale" data-tq-stale="">
              {t(staleCount === 1 ? 'grid.query.staleOne' : 'grid.query.staleMany', { count: staleCount })}{' · '}
              <button type="button" onClick={onRefresh} data-tq-refresh="">{t('grid.query.refresh')}</button>
            </span>
          )}

          <span className="ecr-tq-count" data-tq-count="" {...(slow ? { 'data-tq-busy': '' } : {})}>
            {countText}
            {slow && onCancel !== undefined && (
              <>
                {' '}
                <button type="button" onClick={onCancel} data-tq-cancel="">{t('grid.query.cancel')}</button>
              </>
            )}
          </span>
        </div>
      )}
      {/* AC-0 22.12: the filter hides every row — said in words, with a way out next to it; the bar above stays. */}
      {noMatch && (
        <div className="ecr-tq-hidden" role="status" data-tq-no-match="">
          {t('grid.query.noMatch')}{' '}
          <Button
            variant="light"
            data-tq-no-match-clear=""
            onClick={() => {
              addRef.current?.focus(); // the button goes away with the filter: focus stays in the bar
              onChange({ ...query, filters: [] });
            }}
          >
            {t('grid.query.clearFilter')}
          </Button>
        </div>
      )}
      {hiddenRow !== null && (
        <div className="ecr-tq-hidden" role="status" data-testid="tq-hidden-row">
          {t('grid.query.hiddenRow', { row: hiddenRow })}{' '}
          <Button variant="light" onClick={onShowHiddenRow} data-tq-show-hidden="">
            {t('grid.query.showHidden')}
          </Button>
          <Button variant="subtle" onClick={onDismissHiddenRow} aria-label={t('grid.query.dismissHidden')}>
            ×
          </Button>
        </div>
      )}
    </>
  );

  return (
    <>
      <Popover
        opened={draft !== null}
        onChange={(open) => { if (!open) setDraft(null); }}
        position="bottom-start"
        shadow="md"
        trapFocus
        withinPortal
      >
        <Popover.Target>
          <Button
            ref={addRef}
            variant="default"
            data-tq-add=""
            aria-haspopup="dialog"
            aria-expanded={draft !== null}
            onKeyDown={onBarKeyDown}
            className="ecr-tq-add"
            aria-label={t('grid.query.add')}
            title={t('grid.query.add')}
            onClick={() => { setSearch(''); setDraft(draft === null ? { index: -1, col: '', op: 'eq', v: '', v2: '', vs: [] } : null); }}
          >
            <FilterButtonFace />
          </Button>
        </Popover.Target>
        <Popover.Dropdown data-tq-editor="" role="dialog" aria-label={t('grid.query.editorLabel')}>
          {draft !== null && draftColumn === undefined && (
            <Stack gap="xs">
              <TextInput
                autoFocus
                label={t('grid.query.searchColumn')}
                value={search}
                onChange={(event) => setSearch(event.currentTarget.value)}
                data-tq-column-search=""
              />
              {takenText !== null && <Text size="xs" role="status" data-tq-taken="">{takenText}</Text>}
              <div className="ecr-tq-columns" role="list">
                {found.length === 0 && takenText === null && <Text size="xs" c="dimmed">{t('grid.query.noColumns')}</Text>}
                {found.map((column) => (
                  <Button key={column.code} variant="subtle" fullWidth justify="flex-start" role="listitem" onClick={() => startDraft(column)} data-tq-column={column.code}>
                    {titleOf(column.code)}
                  </Button>
                ))}
              </div>
              <ListPartNote part={foundCount > found.length ? { shown: found.length, total: foundCount } : null} narrow />
            </Stack>
          )}
          {draft !== null && draftColumn !== undefined && (
            <Stack
              gap="xs"
              onKeyDown={(event) => {
                if (event.key === 'Enter' && (event.target as HTMLElement).tagName !== 'BUTTON') { event.preventDefault(); commit(); }
              }}
            >
              <Text size="sm" fw={500}>{titleOf(draftColumn.code)}</Text>
              <NativeSelect
                label={t('grid.query.operator')}
                value={draft.op}
                data={draftOps.map((op) => ({ value: op, label: OpLabels[op]() }))}
                onChange={(event) => setDraft({ ...draft, op: event.currentTarget.value as FilterOp })}
                data-tq-operator=""
              />
              {needsValue && (draftKind === 'set' || draftKind === 'bool') && (
                <>
                {list?.searchable === true && (
                  <TextInput
                    label={t('grid.query.searchValue')}
                    value={valueSearch}
                    onChange={(event) => setValueSearch(event.currentTarget.value)}
                    // Enter ends the search text; the condition is applied by «Apply».
                    onKeyDown={(event) => { if (event.key === 'Enter') { event.preventDefault(); event.stopPropagation(); } }}
                    data-tq-value-search=""
                  />
                )}
                {list?.searchable === true && !listing && (
                  <Text size="xs" c="dimmed" aria-live="polite" data-tq-values-shown="">
                    {list.total === 0
                      ? t('grid.query.noValues')
                      : list.total > list.matches
                        ? t('grid.query.valuesShown', { shown: list.matches, total: list.total })
                        : t('grid.query.valuesFound', { total: list.total })}
                  </Text>
                )}
                <Stack gap="xs" className="ecr-tq-columns" aria-busy={listing || list === null}>
                  {(listing || list === null) && <Text size="xs" c="dimmed" role="status" data-tq-counting="">{t('common.loading')}</Text>}
                  {list?.shown.map((option) => (
                    <Checkbox
                      key={option.value}
                      checked={draft.vs.includes(option.value)}
                      {...(option.count === 0 ? { className: 'ecr-tq-zero', 'data-tq-zero': '' } : {})}
                      label={option.count === null ? option.label : `${option.label} (${formatNumber(option.count)})`}
                      onChange={(event) => {
                        const on = event.currentTarget.checked;
                        setDraft({ ...draft, vs: on ? [...draft.vs, option.value] : draft.vs.filter((value) => value !== option.value) });
                      }}
                    />
                  ))}
                </Stack>
                </>
              )}
              {needsValue && draftKind !== 'set' && draftKind !== 'bool' && (
                <TextInput
                  autoFocus
                  label={t('grid.query.value')}
                  type={draftKind === 'date' && draft.op === 'between' ? 'date' : 'text'}
                  value={draft.v}
                  onChange={(event) => setDraft({ ...draft, v: event.currentTarget.value })}
                  data-tq-value=""
                />
              )}
              {needsValue && draft.op === 'between' && (
                <TextInput
                  label={t('grid.query.valueTo')}
                  type={draftKind === 'date' ? 'date' : 'text'}
                  value={draft.v2}
                  onChange={(event) => setDraft({ ...draft, v2: event.currentTarget.value })}
                  data-tq-value2=""
                />
              )}
              <Group gap="xs" justify="flex-end">
                <Button variant="default" onClick={() => setDraft(null)}>{t('grid.query.cancel')}</Button>
                <Button onClick={commit} data-tq-apply="">{t('grid.query.apply')}</Button>
              </Group>
            </Stack>
          )}
        </Popover.Dropdown>
      </Popover>
      {/* The live region is always mounted: a region that appears together with its text is not announced. No `role="status"`: in
          the grid that role belongs to the save indicator (`DocumentGrid.a11y-status.test.tsx`); `aria-live` alone is announced too. */}
      <VisuallyHidden aria-live="polite" aria-atomic="true" data-tq-live="">
        {active && failed ? t('grid.query.notApplied') : countText}
      </VisuallyHidden>
      {rowsRef === undefined ? rows : rowsPlace !== null && createPortal(rows, rowsPlace)}
    </>
  );
}

/** The query bar; `memo` — a grid re-render does not touch it, and its state does not re-render the grid. Lazy-loaded by the grid. */
export const TableQueryBar = memo(TableQueryBarView);

export default TableQueryBar;
