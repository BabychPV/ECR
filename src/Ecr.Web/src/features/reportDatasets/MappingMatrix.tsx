import { memo, startTransition, Suspense, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type DragEvent, type JSX, type KeyboardEvent } from 'react';
import { ActionIcon, Box, Button, Checkbox, Group, Loader, NativeSelect, Select, Stack, Table, Text, TextInput, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { RemovedNotice } from './ColumnBulkBar';
import { allChecked, applyCheck, NoChecked, pruneChecked, type CheckedColumns } from './columnChecks';
import {
  isValidCode,
  mapOf,
  mapText,
  type CellRef,
  type ColumnShift,
  type DatasetColumnKind,
  type DatasetColumnSpec,
  type DatasetMapSpec,
  type DatasetSpec,
} from './draftModel';
import { baseTitle } from './sourceBase';
import { copyText, liveCells, pasteResult, rectangle, sameCell, toggleCell, type MapChange } from './matrixSelection';
import { createValueStore, useStoreValue, type ValueStore } from './valueStore';
import { lazyPart } from '@/shared/ui/lazyPart';

// Bulk actions panel (with a confirmation dialog) — as a separate chunk: the editor route budget (D-132, 250 KB gzip).
const ColumnBulkBar = lazyPart(async () => ({ default: (await import('./ColumnBulkBar')).ColumnBulkBar }));

const ColumnKinds: readonly DatasetColumnKind[] = ['Text', 'Number', 'WideNumber', 'Date', 'Bool', 'Key'];
const KindOptions = ColumnKinds.map((kind) => ({ value: kind, label: kind }));

function kindOf(value: string | null): DatasetColumnKind {
  return ColumnKinds.find((kind) => kind === value) ?? 'Text';
}

/** Source column label: the number and its own label or the table. */
export function sourceTitle(spec: DatasetSpec, ordinal: number): string {
  const source = spec.sources[ordinal - 1];
  if (!source) {
    return String(ordinal);
  }

  const fallback =
    baseTitle(source) ?? (source.shape === 'CalcSubject' ? (source.calcSubjectCode ?? '') : `${source.templateCode}.${source.tableCode}`);
  const label = source.label !== null && source.label.length > 0 ? source.label : fallback;
  return `${String(ordinal)}. ${label}`;
}

type PickKeys = { readonly shiftKey: boolean; readonly ctrlKey: boolean; readonly metaKey: boolean };

/**
 * Row actions. One object for the whole life of the matrix (functions inside reach fresh state via a reference) — so a
 * row in which nothing changed is not redrawn. ⚠ A row does not know its own number: the number changes in all rows
 * below a removed column, and a row that held it in props would be redrawn along with them (at 532 columns —
 * about two seconds per deletion). Actions take the column code, and look the number up in the fresh description.
 */
interface RowApi {
  readonly pick: (cell: CellRef, keys: PickKeys) => void;
  readonly cellKey: (event: KeyboardEvent<HTMLElement>, code: string, source: number) => void;
  readonly updateKind: (code: string, kind: DatasetColumnKind) => void;
  readonly step: (code: string, delta: number) => void;
  readonly remove: (code: string) => void;
  readonly check: (code: string, on: boolean, shift: boolean) => void;
  readonly checkAll: (on: boolean) => void;
  readonly dragStart: (event: DragEvent<HTMLElement>, code: string) => void;
  readonly dragEnd: () => void;
  readonly dragOver: (event: DragEvent<HTMLElement>, code: string) => void;
  readonly drop: (event: DragEvent<HTMLElement>, code: string) => void;
}

/**
 * Selection by rows: column code → numbers of selected sources joined by commas. A row subscribes to its own value, so a selection
 * change (click, arrows) redraws only the rows where it changed, not the table.
 *
 * ⚠ Why not a row prop: the library `Table` creates a new context on every one of its renders, and all cells of all rows
 * are redrawn, whatever the row `memo` says. At two hundred columns that is over a hundred milliseconds per arrow press.
 */
interface SelectionStore {
  readonly subscribe: (listener: () => void) => () => void;
  readonly get: (column: string) => string;
  readonly set: (next: ReadonlyMap<string, string>) => void;
}

function createSelectionStore(): SelectionStore {
  let current: ReadonlyMap<string, string> = new Map();
  const listeners = new Set<() => void>();
  return {
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    get: (column) => current.get(column) ?? '',
    set: (next) => {
      const same = next.size === current.size && [...next].every(([column, sources]) => current.get(column) === sources);
      if (same) {
        return;
      }

      current = next;
      listeners.forEach((listener) => listener());
    },
  };
}

/** What the table body renders: the description and the drag state. Lives in the store — see `MatrixBody`. */
interface BodyState {
  readonly spec: DatasetSpec;
  readonly dragCode: string | null;
  readonly dropCode: string | null;
}

interface RowProps {
  readonly column: DatasetColumnSpec;
  readonly isFirst: boolean;
  readonly isLast: boolean;
  readonly readOnly: boolean;
  /** There is a checkbox column for bulk actions. */
  readonly bulk: boolean;
  /** The column mapping in each source in order; `undefined` — not set. */
  readonly maps: readonly (DatasetMapSpec | undefined)[];
  readonly titles: readonly string[];
  readonly selection: SelectionStore;
  readonly checks: ValueStore<CheckedColumns>;
  readonly dropTarget: boolean;
  readonly api: RowApi;
}

function sameItems<T>(a: readonly T[], b: readonly T[]): boolean {
  return a.length === b.length && a.every((item, index) => item === b[index]);
}

const noop = (): void => undefined;

/** Column checkbox: subscribed to its own value, so selecting dozens of columns does not redraw the rows. */
const RowCheck = memo(function RowCheck({ code, checks, api }: { readonly code: string; readonly checks: ValueStore<CheckedColumns>; readonly api: RowApi }): JSX.Element {
  const on = useStoreValue(checks, (value) => value.has(code));
  return (
    <Checkbox
      size="xs"
      checked={on}
      data-matrix-check=""
      aria-label={t('reportDatasets.matrix.selectColumn', { column: code })}
      onChange={noop}
      onClick={(event) => api.check(code, event.currentTarget.checked, event.shiftKey)}
    />
  );
});

/** Header checkbox: select all / clear selection; «partial» when not all are selected. */
const AllCheck = memo(function AllCheck({
  checks,
  spec,
  api,
}: {
  readonly checks: ValueStore<CheckedColumns>;
  readonly spec: ValueStore<BodyState>;
  readonly api: RowApi;
}): JSX.Element {
  const count = useStoreValue(checks, (value) => value.size);
  const total = useStoreValue(spec, (value) => value.spec.columns.length);
  return (
    <Checkbox
      size="xs"
      checked={total > 0 && count === total}
      indeterminate={count > 0 && count < total}
      disabled={total === 0}
      aria-label={t('reportDatasets.matrix.selectAllColumns')}
      onChange={(event) => api.checkAll(event.currentTarget.checked)}
    />
  );
});

/**
 * A matrix row. ⚠ Speed: a row has a type dropdown and one button per source; on a dataset of two hundred columns
 * redrawing all rows on every key press gave a noticeable input lag. A row is redrawn only
 * when something of its own changed.
 */
const MatrixRow = memo(
  function MatrixRow({ column, isFirst, isLast, readOnly, bulk, maps, titles, selection, checks, dropTarget, api }: RowProps): JSX.Element {
    const selectedSources = useSyncExternalStore(selection.subscribe, () => selection.get(column.code));
    const picked = selectedSources.length === 0 ? [] : selectedSources.split(',');
    return (
      <Table.Tr
        {...(dropTarget ? { bg: 'var(--mantine-primary-color-light)' } : {})}
        onDragOver={(event) => api.dragOver(event, column.code)}
        onDrop={(event) => api.drop(event, column.code)}
      >
        {bulk && (
          <Table.Td>
            <RowCheck code={column.code} checks={checks} api={api} />
          </Table.Td>
        )}
        <Table.Th scope="row">
          <Group gap="xs" wrap="nowrap">
            {!readOnly && (
              <Text
                span
                size="sm"
                c="dimmed"
                aria-hidden="true"
                draggable
                data-matrix-drag=""
                title={t('reportDatasets.matrix.dragHint')}
                style={{ cursor: 'grab' }}
                onDragStart={(event) => api.dragStart(event, column.code)}
                onDragEnd={api.dragEnd}
              >
                ⠿
              </Text>
            )}
            {/* Long codes (60+ characters) wrap: otherwise the table is wider than the screen and the first column runs off the edge. */}
            <Text size="sm" ff="monospace" style={{ overflowWrap: 'anywhere' }}>
              {column.code}
            </Text>
          </Group>
        </Table.Th>
        <Table.Td>
          {/* The list of the browser, not of the library: that one was more than half of the time a row takes to draw. */}
          {readOnly ? (
            <Text size="sm">{column.kind}</Text>
          ) : (
            <NativeSelect
              size="xs"
              miw={110}
              aria-label={t('reportDatasets.matrix.kindOf', { column: column.code })}
              data={KindOptions}
              value={column.kind}
              onChange={(event) => api.updateKind(column.code, kindOf(event.currentTarget.value))}
            />
          )}
        </Table.Td>
        {maps.map((map, index) => {
          const cell: CellRef = { column: column.code, source: index + 1 };
          const isSelected = picked.includes(String(index + 1));
          const text = map === undefined ? t('reportDatasets.matrix.unmapped') : mapText(map);
          return (
            <Table.Td
              key={index}
              {...(isSelected ? { bg: 'var(--mantine-primary-color-light)' } : {})}
              {...(map === undefined ? { 'data-unmapped': '' } : {})}
            >
              <UnstyledButton
                w="100%"
                aria-pressed={isSelected}
                aria-label={t('reportDatasets.matrix.cellOf', {
                  column: column.code,
                  source: titles[index] ?? String(index + 1),
                  value: text,
                })}
                data-matrix-cell={`${column.code}:${String(index + 1)}`}
                onClick={(event) => api.pick(cell, event)}
                onKeyDown={(event) => api.cellKey(event, column.code, index + 1)}
              >
                {map === undefined ? (
                  <Text size="sm" c="statusWarning">
                    {text}
                  </Text>
                ) : (
                  <Text size="sm" ff="monospace" style={{ overflowWrap: 'anywhere' }}>
                    {text}
                  </Text>
                )}
              </UnstyledButton>
            </Table.Td>
          );
        })}
        {!readOnly && (
          <Table.Td>
            <Group gap="xs" wrap="nowrap">
              <ActionIcon
                variant="subtle"
                color="gray"
                disabled={isFirst}
                aria-label={t('reportDatasets.matrix.moveUp', { column: column.code })}
                onClick={() => api.step(column.code, -1)}
              >
                <span aria-hidden="true">↑</span>
              </ActionIcon>
              <ActionIcon
                variant="subtle"
                color="gray"
                disabled={isLast}
                aria-label={t('reportDatasets.matrix.moveDown', { column: column.code })}
                onClick={() => api.step(column.code, 1)}
              >
                <span aria-hidden="true">↓</span>
              </ActionIcon>
              <ActionIcon
                variant="subtle"
                color="statusError"
                aria-label={t('reportDatasets.matrix.remove', { column: column.code })}
                onClick={() => api.remove(column.code)}
              >
                <span aria-hidden="true">×</span>
              </ActionIcon>
            </Group>
          </Table.Td>
        )}
      </Table.Tr>
    );
  },
  (before, after) =>
    before.column === after.column &&
    before.isFirst === after.isFirst &&
    before.isLast === after.isLast &&
    before.readOnly === after.readOnly &&
    before.bulk === after.bulk &&
    before.selection === after.selection &&
    before.checks === after.checks &&
    before.dropTarget === after.dropTarget &&
    before.api === after.api &&
    sameItems(before.maps, after.maps) &&
    sameItems(before.titles, after.titles),
);

/**
 * The «new column» row under the matrix. A separate component with its own state: while a person types a code, the matrix above it is not
 * redrawn.
 */
const AddColumnRow = memo(function AddColumnRow({
  columns,
  span,
  bulk,
  onAdd,
}: {
  readonly columns: readonly DatasetColumnSpec[];
  /** Columns of the table after the name and the type. */
  readonly span: number;
  readonly bulk: boolean;
  readonly onAdd: (column: DatasetColumnSpec) => void;
}): JSX.Element {
  const [newCode, setNewCode] = useState('');
  const [newKind, setNewKind] = useState<DatasetColumnKind>('Text');
  const code = newCode.trim();
  const wanted = code.toLowerCase();
  const taken = columns.some((column) => column.code.toLowerCase() === wanted);
  const canAdd = isValidCode(code) && !taken;

  const add = (): void => {
    if (!canAdd) {
      return;
    }

    onAdd({ code, kind: newKind });
    setNewCode('');
  };

  return (
    <Table.Tfoot>
      {/* The last row of a table body has no line under it. */}
      <Table.Tr style={{ borderTop: '1px solid var(--table-border-color)' }}>
        {bulk && <Table.Td />}
        <Table.Td>
          <TextInput
            size="xs"
            aria-label={t('reportDatasets.matrix.newCode')}
            placeholder={t('reportDatasets.matrix.newCode')}
            value={newCode}
            error={code.length > 0 && !canAdd ? (taken ? t('reportDatasets.matrix.codeTaken') : t('reportDatasets.create.codeInvalid')) : undefined}
            onChange={(event) => setNewCode(event.currentTarget.value)}
            onKeyDown={(event) => {
              if (event.key === 'Enter') {
                add();
              }
            }}
          />
        </Table.Td>
        <Table.Td>
          <Select
            size="xs"
            miw={110}
            aria-label={t('reportDatasets.matrix.newKind')}
            allowDeselect={false}
            data={KindOptions}
            value={newKind}
            onChange={(value) => setNewKind(kindOf(value))}
          />
        </Table.Td>
        <Table.Td colSpan={span}>
          <Button size="xs" variant="default" disabled={!canAdd} onClick={add}>
            {t('reportDatasets.matrix.addColumn')}
          </Button>
        </Table.Td>
      </Table.Tr>
    </Table.Tfoot>
  );
});

/** Rows drawn with the page and in each next part, and the height of one that is not drawn yet, px. */
const RowsAtOnce = 24;
const RowHeight = 39;

/** Runs the work when the browser has nothing else to do, at the latest in 200 ms; the answer calls it off. */
function whenIdle(work: () => void): () => void {
  if (typeof window.requestIdleCallback === 'function') {
    const idle = window.requestIdleCallback(work, { timeout: 200 });
    return () => window.cancelIdleCallback(idle);
  }

  const timer = window.setTimeout(work, 0);
  return () => window.clearTimeout(timer);
}

/**
 * How many rows are drawn. A dataset of five hundred columns took seconds in one piece, and the page had neither its headings nor an
 * answer to a click until the last row; now the rows come in parts, and a click goes between them.
 */
function useDrawnRows(total: number): number {
  const [drawn, setDrawn] = useState(RowsAtOnce);
  const waiting = drawn < total;
  useEffect(() => {
    if (!waiting) return undefined;

    // Not at once after the last part: the other cards of the page come at a lower priority than a transition and would wait for every row.
    return whenIdle(() => startTransition(() => setDrawn(drawn + RowsAtOnce)));
  }, [waiting, drawn]);

  // Once everything is there, a column added later is drawn at once with the others.
  const [complete, setComplete] = useState(!waiting);
  if (!waiting && !complete) setComplete(true);

  return complete ? total : Math.min(drawn, total);
}

/** The bar, the table and the head of the application fit into one window; the pinned heading does not cover a cell that gets the focus. */
const MatrixScrollStyle = { maxHeight: 'max(320px, calc(100dvh - 260px))', overflowY: 'auto', position: 'relative', scrollPaddingTop: 48 } as const;

/**
 * The table body and the «new column» row. The description is taken from the store, not from props.
 *
 * ⚠ Why: the library `Table` creates a NEW context on every own render, and all its `Td`/`Th` are redrawn again
 * despite the row `memo` (measured: moving one column out of 532 — ~2 s). While the description came as a table prop, any
 * change of it redrew the table itself. Now the table (the shell) stays in place, and only the body picks up a description change.
 */
const MatrixBody = memo(function MatrixBody({
  store,
  titles,
  readOnly,
  bulk,
  selection,
  checks,
  api,
  onAddColumn,
}: {
  readonly store: ValueStore<BodyState>;
  readonly titles: readonly string[];
  readonly readOnly: boolean;
  readonly bulk: boolean;
  readonly selection: SelectionStore;
  readonly checks: ValueStore<CheckedColumns>;
  readonly api: RowApi;
  readonly onAddColumn: (column: DatasetColumnSpec) => void;
}): JSX.Element {
  const { spec, dragCode, dropCode } = useStoreValue(store, (value) => value);
  const last = spec.columns.length - 1;
  const drawn = useDrawnRows(spec.columns.length);
  const width = spec.sources.length + (readOnly ? 2 : 3) + (bulk ? 1 : 0);
  return (
    <>
      <Table.Tbody>
        {spec.columns.slice(0, drawn).map((column, rowIndex) => (
          <MatrixRow
            key={column.code}
            column={column}
            isFirst={rowIndex === 0}
            isLast={rowIndex === last}
            readOnly={readOnly}
            bulk={bulk}
            maps={spec.sources.map((_, index) => mapOf(spec, { column: column.code, source: index + 1 }))}
            titles={titles}
            selection={selection}
            checks={checks}
            dropTarget={dragCode !== null && dropCode === column.code}
            api={api}
          />
        ))}
        {drawn < spec.columns.length && (
          <Table.Tr data-matrix-rest={spec.columns.length - drawn}>
            <Table.Td colSpan={width} h={(spec.columns.length - drawn) * RowHeight} style={{ verticalAlign: 'top' }}>
              <Group gap="xs">
                <Loader size="xs" aria-hidden="true" />
                <Text size="sm" c="dimmed">
                  {t('reportDatasets.matrix.rowsComing', { drawn, total: spec.columns.length })}
                </Text>
              </Group>
            </Table.Td>
          </Table.Tr>
        )}
        {spec.columns.length === 0 && (
          <Table.Tr>
            <Table.Td colSpan={width}>
              <Text size="sm" c="dimmed">
                {t('reportDatasets.matrix.noColumns')}
              </Text>
            </Table.Td>
          </Table.Tr>
        )}
      </Table.Tbody>
      {!readOnly && <AddColumnRow columns={spec.columns} span={spec.sources.length + 1} bulk={bulk} onAdd={onAddColumn} />}
    </>
  );
});

/**
 * The mapping matrix (PLAN.md 7.3): rows — dataset columns, columns — sources, a cell — how the column is taken from
 * the source. An unfilled cell is marked. A click selects a cell; the page side panel edits it.
 *
 * Several cells: Shift + click — a rectangle from the selected one, Ctrl + click — add or remove one; arrows move
 * between cells, Shift + arrow stretches the rectangle. Ctrl+C puts the selection into the clipboard with matrix labels (rows and tabs),
 * Ctrl+V parses the same text back into mappings, Delete clears the selected cells. A row is dragged by its
 * handle; the «up / down» buttons remain — that is the keyboard path.
 *
 * Bulk actions over columns (`onRemoveColumns`): a checkbox in every row (Shift + click — a range, Ctrl+A on a checkbox —
 * all), a «selected N · delete · move» panel above the table. Without `onRemoveColumns` there are no checkboxes.
 *
 * ⚠ A plain table, not the `@revolist/react-datagrid` grid (PLAN.md 7.8): there is no virtual scrolling. The matrix is hundreds of
 * rows, and a table gives row and column headers to the screen reader without its own wiring; speed is kept by
 * an action redrawing only the changed rows (see `MatrixBody`, `RowApi`).
 */
export const MappingMatrix = memo(function MappingMatrix({
  spec,
  selected,
  readOnly,
  onSelect,
  highlightSource,
  selection,
  onSelectionChange,
  onMapsChange,
  onAddColumn,
  onUpdateColumn,
  onRemoveColumn,
  onMoveColumn,
  onRemoveColumns,
  onMoveColumns,
  removedNotice,
}: {
  readonly spec: DatasetSpec;
  readonly selected: CellRef | null;
  readonly readOnly: boolean;
  readonly onSelect: (cell: CellRef) => void;
  /** The source selected on the timeline: its column header is highlighted. */
  readonly highlightSource?: number | null;
  /** All selected cells together with the main one; not passed — only one is selected. */
  readonly selection?: readonly CellRef[];
  readonly onSelectionChange?: (cells: readonly CellRef[]) => void;
  /** Paste from the clipboard and clearing of selected cells; not passed — the matrix cannot do it. */
  readonly onMapsChange?: (changes: readonly MapChange[]) => void;
  readonly onAddColumn: (column: DatasetColumnSpec) => void;
  readonly onUpdateColumn: (code: string, patch: Partial<DatasetColumnSpec>) => void;
  readonly onRemoveColumn: (code: string) => void;
  readonly onMoveColumn: (code: string, toIndex: number) => void;
  /** Delete the selected columns in one action; not passed — there are no checkboxes and no bulk actions panel. */
  readonly onRemoveColumns?: (codes: readonly string[]) => void;
  readonly onMoveColumns?: (codes: readonly string[], shift: ColumnShift) => void;
  /** A recent deletion that can still be undone. */
  readonly removedNotice?: RemovedNotice | null;
}): JSX.Element {
  const root = useRef<HTMLDivElement>(null);
  const [dragCode, setDragCode] = useState<string | null>(null);
  const [dropCode, setDropCode] = useState<string | null>(null);
  /** How many cells of the last paste were skipped (a reference to a join that the source does not have); 0 — none. */
  const [pasteSkipped, setPasteSkipped] = useState(0);
  const cells = liveCells(spec, selection ?? (selected === null ? [] : [selected]));
  const bulk = !readOnly && onRemoveColumns !== undefined;

  const pick = (cell: CellRef, keys: PickKeys): void => {
    if (onSelectionChange === undefined) {
      onSelect(cell);
      return;
    }

    if (keys.shiftKey && selected !== null) {
      onSelectionChange(rectangle(spec, selected, cell));
      return;
    }

    if (keys.ctrlKey || keys.metaKey) {
      const next = toggleCell(cells, cell);
      const head = next[0];
      if (head === undefined) {
        return;
      }

      // The main cell was deselected — the first of the rest becomes the main one: the side editor does not stay on an unselected one.
      if (selected === null || !next.some((item) => sameCell(item, selected))) {
        onSelect(head);
      }

      onSelectionChange(next);
      return;
    }

    onSelect(cell);
    onSelectionChange([cell]);
  };

  const cellKey = (event: KeyboardEvent<HTMLElement>, code: string, source: number): void => {
    const step =
      event.key === 'ArrowUp' ? [-1, 0] : event.key === 'ArrowDown' ? [1, 0] : event.key === 'ArrowLeft' ? [0, -1] : event.key === 'ArrowRight' ? [0, 1] : null;
    if (step !== null) {
      const row = spec.columns.findIndex((column) => column.code === code);
      const nextSource = source + (step[1] ?? 0);
      const column = spec.columns[row + (step[0] ?? 0)];
      const target = column === undefined ? null : root.current?.querySelector<HTMLElement>(`[data-matrix-cell="${column.code}:${String(nextSource)}"]`);
      if (!column || !target) {
        return;
      }

      event.preventDefault();
      target.focus();
      pick({ column: column.code, source: nextSource }, { shiftKey: event.shiftKey, ctrlKey: false, metaKey: false });
      return;
    }

    if ((event.key === 'Delete' || event.key === 'Backspace') && !readOnly && onMapsChange !== undefined) {
      const filled = cells.filter((cell) => mapOf(spec, cell) !== undefined);
      if (filled.length > 0) {
        event.preventDefault();
        onMapsChange(filled.map((cell) => ({ cell, map: null })));
      }
    }
  };

  /** The clipboard is listened to only from matrix cells: in the «new column code» field Ctrl+C / Ctrl+V stay ordinary. */
  const fromCell = (target: EventTarget): boolean => target instanceof HTMLElement && target.closest('[data-matrix-cell]') !== null;

  // Source labels — as a key string: the array stays the same until the labels change (otherwise any edit
  // of a mapping that yields a new copy of `sources` would redraw the whole table).
  const titlesKey = spec.sources.map((_, index) => sourceTitle(spec, index + 1)).join('\u0001');
  const titles = useMemo(() => (titlesKey.length === 0 ? [] : titlesKey.split('\u0001')), [titlesKey]);
  const [selectionStore] = useState(createSelectionStore);
  useLayoutEffect(() => {
    const byColumn = new Map<string, string>();
    for (const cell of cells) {
      const before = byColumn.get(cell.column);
      byColumn.set(cell.column, before === undefined ? String(cell.source) : `${before},${String(cell.source)}`);
    }

    selectionStore.set(byColumn);
  });

  const [bodyStore] = useState(() => createValueStore<BodyState>({ spec, dragCode: null, dropCode: null }));
  useLayoutEffect(() => {
    const now = bodyStore.get();
    if (now.spec !== spec || now.dragCode !== dragCode || now.dropCode !== dropCode) {
      bodyStore.set({ spec, dragCode, dropCode });
    }
  });

  const [specStore] = useState(() => createValueStore<DatasetSpec>(spec));
  useLayoutEffect(() => specStore.set(spec));

  // Column selection by checkboxes. A column that is no longer in the description is removed from the selection.
  const [checks] = useState(() => createValueStore<CheckedColumns>(NoChecked));
  const anchor = useRef<string | null>(null);
  useLayoutEffect(() => checks.set(pruneChecked(checks.get(), spec.columns)), [checks, spec.columns]);

  // Fresh actions of this render — by reference: `api` itself does not change, so rows are not redrawn because of it.
  const latest = useRef({ pick, cellKey, onUpdateColumn, onMoveColumn, onRemoveColumn, dragCode, spec });
  useLayoutEffect(() => {
    latest.current = { pick, cellKey, onUpdateColumn, onMoveColumn, onRemoveColumn, dragCode, spec };
  });
  const api = useMemo<RowApi>(
    () => ({
      pick: (cell, keys) => latest.current.pick(cell, keys),
      cellKey: (event, code, source) => latest.current.cellKey(event, code, source),
      updateKind: (columnCode, kind) => latest.current.onUpdateColumn(columnCode, { kind }),
      step: (columnCode, delta) => {
        const at = latest.current.spec.columns.findIndex((column) => column.code === columnCode);
        if (at >= 0) {
          latest.current.onMoveColumn(columnCode, at + delta);
        }
      },
      remove: (columnCode) => latest.current.onRemoveColumn(columnCode),
      check: (code, on, shift) => {
        checks.set(applyCheck(checks.get(), latest.current.spec.columns, anchor.current, code, on, shift));
        anchor.current = code;
      },
      checkAll: (on) => {
        checks.set(on ? allChecked(latest.current.spec.columns) : NoChecked);
        anchor.current = null;
      },
      dragStart: (event, columnCode) => {
        event.dataTransfer.effectAllowed = 'move';
        event.dataTransfer.setData('text/plain', columnCode);
        setDragCode(columnCode);
      },
      dragEnd: () => {
        setDragCode(null);
        setDropCode(null);
      },
      dragOver: (event, code) => {
        if (latest.current.dragCode !== null) {
          event.preventDefault();
          setDropCode(code);
        }
      },
      drop: (event, code) => {
        const moved = latest.current.dragCode;
        if (moved !== null) {
          event.preventDefault();
          const to = latest.current.spec.columns.findIndex((column) => column.code === code);
          if (to >= 0) {
            latest.current.onMoveColumn(moved, to);
          }

          setDragCode(null);
          setDropCode(null);
        }
      },
    }),
    [checks],
  );

  // The table shell is the same element until the source labels, the mode or the highlighted source change: a description change
  // (columns, mappings) does not touch it, hence does not change the `Table` context and does not redraw the cells.
  const table = useMemo(
    () => (
      // F392: the table scrolls in itself, under the bar and with its heading in view: a bar pinned to the page lay on the rows.
      <Table.ScrollContainer minWidth={480} type="native" style={MatrixScrollStyle} data-matrix-scroll="">
        <Table stickyHeader withTableBorder withColumnBorders verticalSpacing={4} data-dataset-matrix="">
          <Table.Thead>
            <Table.Tr>
              {bulk && (
                <Table.Th scope="col" w={40}>
                  <AllCheck checks={checks} spec={bodyStore} api={api} />
                </Table.Th>
              )}
              <Table.Th scope="col">{t('reportDatasets.matrix.column')}</Table.Th>
              <Table.Th scope="col">{t('reportDatasets.matrix.kind')}</Table.Th>
              {titles.map((title, index) => (
                <Table.Th
                  key={index}
                  scope="col"
                  {...(highlightSource === index + 1 ? { bg: 'var(--mantine-primary-color-light)', 'data-matrix-picked': '' } : {})}
                >
                  {title}
                </Table.Th>
              ))}
              {!readOnly && <Table.Th scope="col">{t('reportDatasets.matrix.actions')}</Table.Th>}
            </Table.Tr>
          </Table.Thead>
          <MatrixBody
            store={bodyStore}
            titles={titles}
            readOnly={readOnly}
            bulk={bulk}
            selection={selectionStore}
            checks={checks}
            api={api}
            onAddColumn={onAddColumn}
          />
        </Table>
      </Table.ScrollContainer>
    ),
    [titles, readOnly, bulk, highlightSource, api, selectionStore, bodyStore, checks, onAddColumn],
  );

  return (
    <Stack
      gap="xs"
      ref={root}
      onKeyDown={(event) => {
        // Ctrl+A on a column checkbox — select all columns (on cells and in fields it stays ordinary).
        if (bulk && (event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'a' && event.target instanceof HTMLElement && event.target.closest('[data-matrix-check]') !== null) {
          event.preventDefault();
          checks.set(allChecked(spec.columns));
        }
      }}
      onCopy={(event) => {
        if (!fromCell(event.target) || cells.length === 0) {
          return;
        }

        event.clipboardData.setData('text/plain', copyText(spec, cells));
        event.preventDefault();
      }}
      onPaste={(event) => {
        if (readOnly || onMapsChange === undefined || !fromCell(event.target)) {
          return;
        }

        event.preventDefault();
        const { changes, skipped } = pasteResult(spec, event.clipboardData.getData('text/plain'), cells);
        setPasteSkipped(skipped);
        if (changes.length > 0) {
          onMapsChange(changes);
        }
      }}
    >
      {bulk && (
        <Box py="xs">
          <Suspense fallback={null}>
            <ColumnBulkBar checks={checks} spec={specStore} onRemove={onRemoveColumns} onMove={onMoveColumns} removed={removedNotice ?? null} />
          </Suspense>
        </Box>
      )}
      {table}
      {pasteSkipped > 0 && (
        <Text size="xs" c="statusWarning" role="status" data-matrix-paste-skipped="">
          {t('reportDatasets.matrix.pasteSkippedJoin', { count: pasteSkipped })}
        </Text>
      )}
      {onSelectionChange !== undefined && (
        <Text size="xs" c="dimmed" role="status" data-matrix-status="">
          {cells.length > 1 ? t('reportDatasets.matrix.selectedCount', { count: cells.length }) : t('reportDatasets.matrix.hint')}
        </Text>
      )}
    </Stack>
  );
});
