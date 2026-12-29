import { memo, useCallback, useEffect, useMemo, useRef, useState, type JSX, type KeyboardEvent as ReactKeyboardEvent, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { Button, Popover, VisuallyHidden } from '@mantine/core';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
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
import type { Draft, EditorMemory } from './FilterEditor';
import { filterEditorPiece } from './gridPieces';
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

  const draftColumn = draft === null ? undefined : byCode.get(draft.col);
  const draftKind = draftColumn === undefined ? 'text' : filterKindOf(draftColumn);
  const draftOps = useMemo(() => (draftColumn === undefined ? [] : operatorsOffered(draftColumn, slice.rows, draft?.op)), [draftColumn, slice, draft?.op]);
  const listCode = draftColumn !== undefined && (draftKind === 'set' || draftKind === 'bool') ? draftColumn.code : null;
  const editor = filterEditorPiece.now();
  const memory = useRef<EditorMemory>({ served: null, searchable: null, labels: new Map() });
  const facets = useFacets(slice, loadDistinct === undefined && listCode !== null ? draftColumn : undefined, query, context);

  /** The chips row goes away with the last condition: focus stays on «+ Filter», not at the page start. */
  const change = (next: TableQuery): void => {
    if (next.filters.length === 0 && next.sort.length === 0) addRef.current?.focus();
    onChange(next);
  };

  /**
   * ⛔ The editor opens together with its content: opened empty, it would keep the focus for itself and the first field would not get it (#295).
   * The part is loaded with the grid; not here yet - the editor opens as soon as it is, unless the person has gone on: what is typed into a cell
   * must not land in the filter.
   */
  const open = (next: Draft): void => {
    if (filterEditorPiece.now() !== null) setDraft(next);
    else {
      const from = document.activeElement;
      void filterEditorPiece.get().then((piece) => {
        if (piece !== null && addRef.current !== null && document.activeElement === from) setDraft(next);
      });
    }
  };

  const startDraft = (column: ColumnDto, existing?: { filter: QueryFilter; index: number }): void => {
    open({
      index: existing?.index ?? -1,
      col: column.code,
      op: existing?.filter.op ?? operatorsOffered(column, slice.rows)[0]!,
      v: existing?.filter.v ?? '',
      v2: existing?.filter.v2 ?? '',
      vs: existing?.filter.vs ?? [],
    });
  };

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
            onClick={() => { if (draft === null) open({ index: -1, col: '', op: 'eq', v: '', v2: '', vs: [] }); else setDraft(null); }}
          >
            <FilterButtonFace />
          </Button>
        </Popover.Target>
        <Popover.Dropdown data-tq-editor="" role="dialog" aria-label={t('grid.query.editorLabel')}>
          {editor !== null && draft !== null && (
            <editor.FilterEditor
              draft={draft}
              onDraft={setDraft}
              query={query}
              onQuery={onChange}
              columns={columns}
              titleOf={titleOf}
              onColumn={startDraft}
              column={draftColumn}
              kind={draftKind}
              ops={draftOps}
              opLabel={(op) => OpLabels[op]()}
              nameOf={nameOf}
              context={context}
              facets={facets}
              loadDistinct={loadDistinct}
              memory={memory}
            />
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
