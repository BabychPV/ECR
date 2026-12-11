import { lazy, memo, Suspense, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type DragEvent, type JSX, type KeyboardEvent } from 'react';
import { ActionIcon, Box, Button, Checkbox, Group, Select, Stack, Table, Text, TextInput, UnstyledButton } from '@mantine/core';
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
import { copyText, liveCells, pasteResult, rectangle, sameCell, toggleCell, type MapChange } from './matrixSelection';
import { createValueStore, useStoreValue, type ValueStore } from './valueStore';

// Панель масових дій (з діалогом підтвердження) — окремим чанком: бюджет маршруту редактора (D-132, 250 КБ gzip).
const ColumnBulkBar = lazy(async () => ({ default: (await import('./ColumnBulkBar')).ColumnBulkBar }));

const ColumnKinds: readonly DatasetColumnKind[] = ['Text', 'Number', 'WideNumber', 'Date', 'Bool', 'Key'];
const KindOptions = ColumnKinds.map((kind) => ({ value: kind, label: kind }));

function kindOf(value: string | null): DatasetColumnKind {
  return ColumnKinds.find((kind) => kind === value) ?? 'Text';
}

/** Підпис стовпця джерела: номер і власний підпис або таблиця. */
export function sourceTitle(spec: DatasetSpec, ordinal: number): string {
  const source = spec.sources[ordinal - 1];
  if (!source) {
    return String(ordinal);
  }

  const fallback = source.shape === 'CalcSubject' ? (source.calcSubjectCode ?? '') : `${source.templateCode}.${source.tableCode}`;
  const label = source.label !== null && source.label.length > 0 ? source.label : fallback;
  return `${String(ordinal)}. ${label}`;
}

type PickKeys = { readonly shiftKey: boolean; readonly ctrlKey: boolean; readonly metaKey: boolean };

/**
 * Дії рядка. Обʼєкт один на все життя матриці (функції всередині звертаються до свіжого стану через посилання) — тому
 * рядок, у якому нічого не змінилося, не перемальовується. ⚠ Рядок не знає свого номера: номер міняється в усіх рядках
 * нижче прибраної колонки, і рядок, що тримав його у властивостях, перемальовувався б разом з ними (на 532 колонках —
 * близько двох секунд на кожне видалення). Дії приймають код колонки, а номер шукають у свіжому описі.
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
 * Виділення по рядках: код колонки → номери виділених джерел через кому. Рядок підписаний на своє значення, тому зміна
 * виділення (клік, стрілки) малює знову лише рядки, де воно змінилося, а не таблицю.
 *
 * ⚠ Чому не властивість рядка: `Table` бібліотеки на кожне своє малювання дає новий контекст, і всі комірки всіх рядків
 * малюються знову, хоч би що казав `memo` рядка. На двохстах колонках це понад сто мілісекунд на кожну стрілку.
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

/** Що малює тіло таблиці: опис і стан перетягування. Живе в сховищі — див. `MatrixBody`. */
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
  /** Є стовпець прапорців для масових дій. */
  readonly bulk: boolean;
  /** Відповідність колонки в кожному джерелі за порядком; `undefined` — не задано. */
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

/** Прапорець колонки: підписаний на власне значення, тож вибір десятків колонок не малює рядки заново. */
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

/** Прапорець у шапці: вибрати всі / зняти вибір; «частково», коли вибрано не всі. */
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
 * Рядок матриці. ⚠ Швидкість: у рядку — випадний список типу й по кнопці на джерело; на наборі з двох сотень колонок
 * перемальовування всіх рядків на кожне натискання клавіші давало помітну затримку вводу. Рядок перемальовується лише
 * тоді, коли змінилося щось його власне.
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
            {/* Довгі коди (60+ знаків) переносяться: інакше таблиця ширша за екран і перша колонка тікає за край. */}
            <Text size="sm" ff="monospace" style={{ overflowWrap: 'anywhere' }}>
              {column.code}
            </Text>
          </Group>
        </Table.Th>
        <Table.Td>
          <Select
            size="xs"
            miw={110}
            aria-label={t('reportDatasets.matrix.kindOf', { column: column.code })}
            allowDeselect={false}
            readOnly={readOnly}
            data={KindOptions}
            value={column.kind}
            onChange={(value) => api.updateKind(column.code, kindOf(value))}
          />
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
 * Рядок «нова колонка» під матрицею. Окремий компонент зі своїм станом: поки людина набирає код, матриця над ним не
 * перемальовується.
 */
const AddColumnRow = memo(function AddColumnRow({
  columns,
  span,
  onAdd,
}: {
  readonly columns: readonly DatasetColumnSpec[];
  readonly span: number;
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
      <Table.Tr>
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

/**
 * Тіло таблиці й рядок «нова колонка». Опис бере зі сховища, а не з властивостей.
 *
 * ⚠ Чому так: `Table` бібліотеки на кожне власне малювання дає НОВИЙ контекст, і всі його `Td`/`Th` малюються знову
 * попри `memo` рядків (виміряно: переставити одну колонку з 532 — ~2 с). Поки опис приходив властивістю таблиці, будь-яка
 * його зміна перемальовувала саму таблицю. Тепер таблиця (оболонка) стоїть на місці, а зміну опису підхоплює лише тіло.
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
  return (
    <>
      <Table.Tbody>
        {spec.columns.map((column, rowIndex) => (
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
        {spec.columns.length === 0 && (
          <Table.Tr>
            <Table.Td colSpan={spec.sources.length + (readOnly ? 2 : 3) + (bulk ? 1 : 0)}>
              <Text size="sm" c="dimmed">
                {t('reportDatasets.matrix.noColumns')}
              </Text>
            </Table.Td>
          </Table.Tr>
        )}
      </Table.Tbody>
      {!readOnly && <AddColumnRow columns={spec.columns} span={spec.sources.length + 1 + (bulk ? 1 : 0)} onAdd={onAddColumn} />}
    </>
  );
});

/**
 * Матриця відповідностей (PLAN.md 7.3): рядки — колонки набору, стовпці — джерела, клітинка — як колонка береться з
 * джерела. Незаповнена клітинка позначена. Клік виділяє клітинку; редагує її бічна панель сторінки.
 *
 * Кілька клітинок: Shift + клік — прямокутник від виділеної, Ctrl + клік — додати чи зняти одну; стрілки ведуть
 * клітинками, Shift + стрілка тягне прямокутник. Ctrl+C кладе виділення в буфер написами матриці (рядки й табуляція),
 * Ctrl+V розбирає такий самий текст назад у відповідності, Delete очищує виділені клітинки. Рядок перетягують за
 * ручку; кнопки «вище / нижче» лишаються — це шлях для клавіатури.
 *
 * Масові дії над колонками (`onRemoveColumns`): прапорець у кожному рядку (Shift + клік — діапазон, Ctrl+A на прапорці —
 * усі), панель «вибрано N · видалити · перемістити» над таблицею. Без `onRemoveColumns` прапорців немає.
 *
 * ⚠ Звичайна таблиця, не сітка `@revolist/react-datagrid` (PLAN.md 7.8): віртуальної прокрутки немає. Матриця — сотні
 * рядків, а таблиця дає заголовки рядків і стовпців читачеві екрана без власної обвʼязки; швидкість тримається на тому,
 * що дія перемальовує лише змінені рядки (див. `MatrixBody`, `RowApi`).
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
  /** Джерело, виділене на смузі часу: заголовок його стовпця підсвічено. */
  readonly highlightSource?: number | null;
  /** Усі виділені клітинки разом з головною; не передано — виділяється лише одна. */
  readonly selection?: readonly CellRef[];
  readonly onSelectionChange?: (cells: readonly CellRef[]) => void;
  /** Вставка з буфера й очищення виділених клітинок; не передано — матриця цього не вміє. */
  readonly onMapsChange?: (changes: readonly MapChange[]) => void;
  readonly onAddColumn: (column: DatasetColumnSpec) => void;
  readonly onUpdateColumn: (code: string, patch: Partial<DatasetColumnSpec>) => void;
  readonly onRemoveColumn: (code: string) => void;
  readonly onMoveColumn: (code: string, toIndex: number) => void;
  /** Видалити вибрані колонки однією дією; не передано — прапорців і панелі масових дій немає. */
  readonly onRemoveColumns?: (codes: readonly string[]) => void;
  readonly onMoveColumns?: (codes: readonly string[], shift: ColumnShift) => void;
  /** Недавнє видалення, яке ще можна скасувати. */
  readonly removedNotice?: RemovedNotice | null;
}): JSX.Element {
  const root = useRef<HTMLDivElement>(null);
  const [dragCode, setDragCode] = useState<string | null>(null);
  const [dropCode, setDropCode] = useState<string | null>(null);
  /** Скільки клітинок останньої вставки пропущено (посилання на приєднання, якого в джерелі немає); 0 — нічого. */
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

      // Зняли головну клітинку — головною стає перша з решти: бічний редактор не лишається на невиділеній.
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

  /** Буфер слухаємо лише з клітинок матриці: у полі «код нової колонки» Ctrl+C / Ctrl+V лишаються звичайними. */
  const fromCell = (target: EventTarget): boolean => target instanceof HTMLElement && target.closest('[data-matrix-cell]') !== null;

  // Підписи джерел — рядком-ключем: масив лишається тим самим, доки підписи не змінилися (інакше будь-яка правка
  // відповідності, що дає нову копію `sources`, перемальовувала б усю таблицю).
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

  // Вибір колонок прапорцями. Колонку, якої вже немає в описі, з вибору прибираємо.
  const [checks] = useState(() => createValueStore<CheckedColumns>(NoChecked));
  const anchor = useRef<string | null>(null);
  useLayoutEffect(() => checks.set(pruneChecked(checks.get(), spec.columns)), [checks, spec.columns]);

  // Свіжі дії цього малювання — за посиланням: сам `api` не змінюється, тож рядки не перемальовуються через нього.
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

  // Оболонка таблиці — той самий елемент, доки не змінилися підписи джерел, режим чи підсвічене джерело: зміна опису
  // (колонки, відповідності) її не чіпає, а отже не міняє контекст `Table` і не малює комірки заново.
  const table = useMemo(
    () => (
      <Table.ScrollContainer minWidth={480}>
        <Table withTableBorder withColumnBorders verticalSpacing={4} data-dataset-matrix="">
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
        // Ctrl+A на прапорці колонки — вибрати всі колонки (на клітинках і в полях лишається звичайним).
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
        <Box pos="sticky" top={72} bg="var(--mantine-color-body)" py="xs">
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
