import { memo, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Button, Checkbox, Group, NativeSelect, Popover, Stack, Text, TextInput } from '@mantine/core';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import type { ColumnDistinctDto } from './paging/serverQuery';
import {
  distinctValues,
  filterKindOf,
  operatorsFor,
  type FilterKind,
  type FilterOp,
  type QueryContext,
  type QueryFilter,
  type TableQuery,
} from './tableQuery';
import './tableQueryBar.css';

export interface TableQueryBarProps {
  /** The slice WITHOUT the query (column metadata is already loaded — no new requests). */
  readonly slice: TableSliceDto;
  readonly query: TableQuery;
  readonly onChange: (next: TableQuery) => void;
  readonly shown: number;
  readonly total: number;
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
  /** A server query is on its way (a table longer than one page): the grid still shows the previous rows. */
  readonly busy?: boolean;
  /** The server could not run the query: the grid shows every row, the conditions are kept; `onRefresh` tries again. */
  readonly failed?: boolean;
  /** The set filter list from the server: a long table has only its loaded rows here. Not set — counted from `slice`. */
  readonly loadDistinct?: ((columnCode: string) => Promise<ColumnDistinctDto>) | undefined;
}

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

function kindOf(column: ColumnDto, slice: TableSliceDto): FilterKind {
  return filterKindOf(column, column.dataType === 'Formula' ? slice.rows.slice(0, 50).map((row) => row.cells[column.code]) : undefined);
}

function valueText(filter: QueryFilter, column: ColumnDto | undefined, context: QueryContext): string {
  if (filter.op === 'empty' || filter.op === 'notEmpty') return '';
  if (filter.vs !== undefined) {
    return filter.vs
      .map((value) => (value === '' ? t('grid.query.emptyValue') : column === undefined ? value : (context.labelOf?.(column, value) ?? value)))
      .join(', ');
  }

  return filter.op === 'between' ? `${filter.v ?? ''} – ${filter.v2 ?? ''}` : (filter.v ?? '');
}

function TableQueryBarView(props: TableQueryBarProps): JSX.Element {
  const { slice, query, onChange, shown, total, staleCount, onRefresh, onEscape, context, hiddenRow = null, onShowHiddenRow, onDismissHiddenRow, busy = false, failed = false, loadDistinct } = props;
  const [draft, setDraft] = useState<Draft | null>(null);
  const [search, setSearch] = useState('');
  const addRef = useRef<HTMLButtonElement>(null);
  const columns = slice.columns;
  const byCode = useMemo(() => new Map(columns.map((column) => [column.code, column])), [columns]);
  const active = query.filters.length > 0 || query.sort.length > 0;

  // Ctrl+Shift+L — to the filter bar (as in Excel); Esc — back to the grid.
  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if (event.ctrlKey && event.shiftKey && event.key.toLowerCase() === 'l') {
        event.preventDefault();
        addRef.current?.focus();
      }
    };
    document.addEventListener('keydown', onKey);

    return () => document.removeEventListener('keydown', onKey);
  }, []);

  const found = useMemo(() => {
    const needle = search.trim().toLowerCase();

    return columns.filter((column) => needle === '' || column.header.toLowerCase().includes(needle)).slice(0, 50);
  }, [columns, search]);

  const draftColumn = draft === null ? undefined : byCode.get(draft.col);
  const draftKind = draftColumn === undefined ? 'text' : kindOf(draftColumn, slice);
  const listCode = draftColumn !== undefined && (draftKind === 'set' || draftKind === 'bool') ? draftColumn.code : null;
  const [served, setServed] = useState<{ readonly code: string; readonly list: ColumnDistinctDto | null } | null>(null);
  useEffect(() => {
    if (loadDistinct === undefined || listCode === null) return undefined;
    let live = true;
    setServed(null);
    loadDistinct(listCode).then(
      (list) => { if (live) setServed({ code: listCode, list }); },
      (error: unknown) => {
        if (!live) return;
        setServed({ code: listCode, list: null });
        showApiError(error);
      },
    );

    return () => { live = false; };
  }, [loadDistinct, listCode]);
  const remote = served?.code === listCode ? served.list : null;
  const options = useMemo((): readonly { value: string; count: number | null; label?: string | null }[] => {
    if (listCode === null || draftColumn === undefined) return [];
    if (loadDistinct === undefined) return distinctValues(slice, draftColumn, context);
    // A value chosen before that is not among the most frequent ones stays in the list: it can be taken off.
    const listed = remote?.values ?? [];
    const chosen = (draft?.vs ?? []).filter((value) => !listed.some((item) => item.value === value));

    return [...chosen.map((value) => ({ value, count: null })), ...listed];
  }, [slice, draftColumn, listCode, context, loadDistinct, remote, draft?.vs]);
  const optionText = (option: { value: string; label?: string | null }): string =>
    option.value === '' ? t('grid.query.emptyValue') : (option.label ?? (draftColumn === undefined ? undefined : context.labelOf?.(draftColumn, option.value)) ?? option.value);
  const shownOptions = options.filter((option) => search === '' || optionText(option).toLowerCase().includes(search.trim().toLowerCase()));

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
    const kind = kindOf(column, slice);
    setSearch('');
    setDraft({
      index: existing?.index ?? -1,
      col: column.code,
      op: existing?.filter.op ?? operatorsFor(kind)[0]!,
      v: existing?.filter.v ?? '',
      v2: existing?.filter.v2 ?? '',
      vs: existing?.filter.vs ?? [],
    });
  };

  const needsValue = draft !== null && draft.op !== 'empty' && draft.op !== 'notEmpty';

  return (
    <>
    <div
      className="ecr-tq-bar"
      role="toolbar"
      aria-label={t('grid.query.toolbar')}
      data-table-query-bar=""
      aria-busy={busy}
      onKeyDown={(event) => {
        if (event.key === 'Escape' && draft === null) onEscape();
      }}
    >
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
            onClick={() => { setSearch(''); setDraft(draft === null ? { index: -1, col: '', op: 'eq', v: '', v2: '', vs: [] } : null); }}
          >
            {t('grid.query.add')}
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
              <div className="ecr-tq-columns" role="list">
                {found.length === 0 && <Text size="xs" c="dimmed">{t('grid.query.noColumns')}</Text>}
                {found.map((column) => (
                  <Button key={column.code} variant="subtle" fullWidth justify="flex-start" role="listitem" onClick={() => startDraft(column)} data-tq-column={column.code}>
                    {column.header}
                  </Button>
                ))}
              </div>
            </Stack>
          )}
          {draft !== null && draftColumn !== undefined && (
            <Stack
              gap="xs"
              onKeyDown={(event) => {
                if (event.key === 'Enter' && (event.target as HTMLElement).tagName !== 'BUTTON') { event.preventDefault(); commit(); }
              }}
            >
              <Text size="sm" fw={500}>{draftColumn.header}</Text>
              <NativeSelect
                label={t('grid.query.operator')}
                value={draft.op}
                data={operatorsFor(draftKind).map((op) => ({ value: op, label: OpLabels[op]() }))}
                onChange={(event) => setDraft({ ...draft, op: event.currentTarget.value as FilterOp })}
                data-tq-operator=""
              />
              {needsValue && (draftKind === 'set' || draftKind === 'bool') && (
                <Stack gap="xs" className="ecr-tq-columns" aria-busy={loadDistinct !== undefined && served?.code !== listCode}>
                  {loadDistinct !== undefined && served?.code !== listCode && <Text size="xs" c="dimmed" role="status">{t('common.loading')}</Text>}
                  {remote?.truncated === true && (
                    <>
                      <Text size="xs" c="dimmed" role="status" data-tq-truncated="">
                        {t('grid.query.distinctTruncated', { shown: remote.values.length, total: remote.totalDistinct })}
                      </Text>
                      <TextInput
                        label={t('grid.query.searchValue')}
                        value={search}
                        onChange={(event) => setSearch(event.currentTarget.value)}
                        data-tq-value-search=""
                      />
                    </>
                  )}
                  {shownOptions.map((option) => (
                    <Checkbox
                      key={option.value}
                      checked={draft.vs.includes(option.value)}
                      label={option.count === null ? optionText(option) : `${optionText(option)} (${String(option.count)})`}
                      onChange={(event) => {
                        const on = event.currentTarget.checked;
                        setDraft({ ...draft, vs: on ? [...draft.vs, option.value] : draft.vs.filter((value) => value !== option.value) });
                      }}
                    />
                  ))}
                </Stack>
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

      {query.filters.map((filter, index) => {
        const column = byCode.get(filter.col);
        const label = `${column?.header ?? filter.col} ${OpLabels[filter.op]()} ${valueText(filter, column, context)}`.trim();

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
              onClick={() => onChange({ ...query, filters: query.filters.filter((_, i) => i !== index) })}
            >
              ×
            </button>
          </span>
        );
      })}

      {query.sort.map((sort, index) => {
        const column = byCode.get(sort.col);
        const label = `${column?.header ?? sort.col} ${sort.dir === 'asc' ? '↑' : '↓'}`;

        return (
          <span className="ecr-tq-chip" key={`s:${sort.col}`} data-tq-sort={sort.col}>
            <button type="button" title={t(sort.dir === 'asc' ? 'grid.query.sortAsc' : 'grid.query.sortDesc', { column: column?.header ?? sort.col })}>
              {t('grid.query.sortLabel')} {label}
            </button>
            <button
              type="button"
              aria-label={t('grid.query.removeSort', { column: column?.header ?? sort.col })}
              onClick={() => onChange({ ...query, sort: query.sort.filter((_, i) => i !== index) })}
            >
              ×
            </button>
          </span>
        );
      })}

      {active && (
        <Button variant="subtle" onClick={() => onChange({ filters: [], sort: [] })} data-tq-clear="">
          {t('grid.query.clearAll')}
        </Button>
      )}

      {failed && (
        <span className="ecr-tq-stale" role="status" data-tq-not-applied="">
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

      <span className="ecr-tq-count" aria-live="polite" aria-atomic="true" data-tq-count="">
        {busy ? t('grid.query.applying') : active && !failed ? t('grid.query.count', { shown, total }) : ''}
      </span>
    </div>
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
}

/** The query bar; `memo` — a grid re-render does not touch it, and its state does not re-render the grid. Lazy-loaded by the grid. */
export const TableQueryBar = memo(TableQueryBarView);

export default TableQueryBar;
