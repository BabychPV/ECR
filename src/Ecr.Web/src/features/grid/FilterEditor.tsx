import { useEffect, useMemo, useState, type JSX, type RefObject } from 'react';
import { Button, Checkbox, Group, NativeSelect, Stack, Text, TextInput } from '@mantine/core';
import type { ColumnDto } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { showApiError } from '@/shared/ui/notify';
import type { ColumnDistinctDto } from './paging/serverQuery';
import type { FacetValue, FilterKind, FilterOp, QueryContext, QueryFilter, TableQuery } from './tableQuery';

/** The condition being written. */
export interface Draft {
  readonly index: number; // -1 — a new condition
  readonly col: string;
  readonly op: FilterOp;
  readonly v: string;
  readonly v2: string;
  readonly vs: readonly string[];
}

/** What the editor knows when it is opened again: the last list of the server and the names it gave. */
export interface EditorMemory {
  served: { readonly code: string; readonly search: string; readonly list: ColumnDistinctDto | null } | null;
  /** The column whose list was cut. */
  searchable: string | null;
  readonly labels: Map<string, string>;
}

export interface FilterEditorProps {
  readonly draft: Draft;
  /** `null` - the editor closes. */
  readonly onDraft: (next: Draft | null) => void;
  readonly query: TableQuery;
  readonly onQuery: (next: TableQuery) => void;
  readonly columns: readonly ColumnDto[];
  readonly titleOf: (code: string) => string;
  /** A column was chosen for a new condition. */
  readonly onColumn: (column: ColumnDto) => void;
  /** The column of the condition; not set - it is being chosen. */
  readonly column: ColumnDto | undefined;
  readonly kind: FilterKind;
  readonly ops: readonly FilterOp[];
  readonly opLabel: (op: FilterOp) => string;
  readonly nameOf: (column: ColumnDto, value: string, context: QueryContext, unnamed?: boolean) => string;
  readonly context: QueryContext;
  /** Values of a table that is loaded whole; `null` - still being counted. */
  readonly facets: readonly FacetValue[] | null;
  readonly loadDistinct: ((columnCode: string, search: string, signal: AbortSignal) => Promise<ColumnDistinctDto>) | undefined;
  readonly memory: RefObject<EditorMemory>;
}

/** A pause in typing before the values are searched for on the server. */
const SearchPauseMs = 300;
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
 * The content of «+ Filter»: the column, then its condition.
 *
 * ⚠ Grid chunk budget: loaded apart from the bar (`filterEditorPiece`). What it needs of the grid comes in the props: an import of it would make
 * the whole grid a part of this chunk.
 */
export function FilterEditor(props: FilterEditorProps): JSX.Element {
  const { draft, onDraft, query, onQuery, columns, titleOf, onColumn, column, kind, ops, opLabel, nameOf, context, facets, loadDistinct, memory } = props;
  const [search, setSearch] = useState('');
  // A column with a condition is not offered again: its condition is changed on its mark (fx-filter-list-hides-filtered-columns). A sort hides nothing.
  const { found, foundCount, taken } = useMemo(() => {
    const words = search.toLowerCase().split(/\s+/).filter((word) => word !== '');
    const filtered = new Set(query.filters.map((filter) => filter.col));
    const matches = columns.filter((one) => {
      const title = titleOf(one.code).toLowerCase();

      return words.every((word) => title.includes(word));
    });

    const free = matches.filter((one) => !filtered.has(one.code));

    return { found: free.slice(0, ColumnsShown), foundCount: free.length, taken: matches.filter((one) => filtered.has(one.code)) };
  }, [columns, search, query.filters, titleOf]);
  // Said only to a person who looks for such a column, or when no other column is left.
  const takenText =
    taken.length === 0 || (search.trim() === '' && found.length > 0)
      ? null
      : search.trim() === ''
        ? t('grid.query.allFiltered')
        : t('grid.query.alreadyFiltered', { columns: taken.slice(0, 3).map((one) => titleOf(one.code)).join(', ') + (taken.length > 3 ? ', …' : '') });

  const listCode = column !== undefined && (kind === 'set' || kind === 'bool') ? column.code : null;
  const [served, setServed] = useState(memory.current.served);
  // The search box stays once the list was cut, also while a search gives a short one.
  const [searchable, setSearchable] = useState(memory.current.searchable);
  const [valueSearch, setValueSearch] = useState('');
  const wanted = valueSearch.trim();
  useEffect(() => {
    memory.current.served = served;
    memory.current.searchable = searchable;
  }, [memory, served, searchable]);
  useEffect(() => {
    if (loadDistinct === undefined || listCode === null) return undefined;
    const abort = new AbortController();
    const ask = (): void => {
      loadDistinct(listCode, wanted, abort.signal).then(
        (list) => {
          if (abort.signal.aborted) return;
          for (const item of list.values) if (item.label != null) memory.current.labels.set(`${listCode}:${item.value}`, item.label);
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
  }, [loadDistinct, listCode, wanted, memory]);
  const remote = served?.code === listCode ? served.list : null;
  const listing = loadDistinct !== undefined && listCode !== null && (served?.code !== listCode || served.search !== wanted);
  const chosen = draft.vs;
  // One list for both sources: values counted here from a table that is loaded whole, or served for a longer one.
  const list = useMemo((): ShownList | null => {
    if (column === undefined || listCode === null) return null;
    const labelOf = (value: string): string => (value === '' ? t('grid.query.emptyValue') : nameOf(column, value, context));
    if (loadDistinct === undefined) {
      return facets === null ? null : { ...valueList(facets, chosen, valueSearch, labelOf), searchable: facets.length > ShownValues };
    }
    // What is ticked stays in the list whatever was searched for since: it can be seen and taken off.
    const served = remote?.values ?? [];
    const text = (value: string, label?: string | null): string =>
      value === '' ? labelOf(value) : (label ?? memory.current.labels.get(`${listCode}:${value}`) ?? nameOf(column, value, context, label === null));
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
  }, [column, chosen, listCode, context, loadDistinct, facets, valueSearch, remote, searchable, memory, nameOf]);

  const commit = (): void => {
    const filter: QueryFilter =
      kind === 'set' || kind === 'bool'
        ? { col: draft.col, op: draft.op, ...(draft.op === 'in' ? { vs: draft.vs } : {}) }
        : { col: draft.col, op: draft.op, v: draft.v, ...(draft.op === 'between' ? { v2: draft.v2 } : {}) };
    const filters = draft.index < 0 ? [...query.filters, filter] : query.filters.map((item, i) => (i === draft.index ? filter : item));
    onQuery({ ...query, filters });
    onDraft(null);
  };

  const needsValue = draft.op !== 'empty' && draft.op !== 'notEmpty';

  if (column === undefined) {
    return (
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
          {found.map((one) => (
            <Button key={one.code} variant="subtle" fullWidth justify="flex-start" role="listitem" onClick={() => onColumn(one)} data-tq-column={one.code}>
              {titleOf(one.code)}
            </Button>
          ))}
        </div>
        <ListPartNote part={foundCount > found.length ? { shown: found.length, total: foundCount } : null} narrow />
      </Stack>
    );
  }

  return (
    <Stack
      gap="xs"
      onKeyDown={(event) => {
        if (event.key === 'Enter' && (event.target as HTMLElement).tagName !== 'BUTTON') { event.preventDefault(); commit(); }
      }}
    >
      <Text size="sm" fw={500}>{titleOf(column.code)}</Text>
      <NativeSelect
        label={t('grid.query.operator')}
        value={draft.op}
        data={ops.map((op) => ({ value: op, label: opLabel(op) }))}
        onChange={(event) => onDraft({ ...draft, op: event.currentTarget.value as FilterOp })}
        data-tq-operator=""
      />
      {needsValue && (kind === 'set' || kind === 'bool') && (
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
                onDraft({ ...draft, vs: on ? [...draft.vs, option.value] : draft.vs.filter((value) => value !== option.value) });
              }}
            />
          ))}
        </Stack>
        </>
      )}
      {needsValue && kind !== 'set' && kind !== 'bool' && (
        <TextInput
          autoFocus
          label={t('grid.query.value')}
          type={kind === 'date' && draft.op === 'between' ? 'date' : 'text'}
          value={draft.v}
          onChange={(event) => onDraft({ ...draft, v: event.currentTarget.value })}
          data-tq-value=""
        />
      )}
      {needsValue && draft.op === 'between' && (
        <TextInput
          label={t('grid.query.valueTo')}
          type={kind === 'date' ? 'date' : 'text'}
          value={draft.v2}
          onChange={(event) => onDraft({ ...draft, v2: event.currentTarget.value })}
          data-tq-value2=""
        />
      )}
      <Group gap="xs" justify="flex-end">
        <Button variant="default" onClick={() => onDraft(null)}>{t('grid.query.cancel')}</Button>
        <Button onClick={commit} data-tq-apply="">{t('grid.query.apply')}</Button>
      </Group>
    </Stack>
  );
}
