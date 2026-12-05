import { memo, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type DragEvent, type JSX, type KeyboardEvent } from 'react';
import { ActionIcon, Button, Group, Select, Stack, Table, Text, TextInput, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import {
  isValidCode,
  mapOf,
  mapText,
  type CellRef,
  type DatasetColumnKind,
  type DatasetColumnSpec,
  type DatasetMapSpec,
  type DatasetSpec,
} from './draftModel';
import { copyText, liveCells, pasteResult, rectangle, sameCell, toggleCell, type MapChange } from './matrixSelection';

const ColumnKinds: readonly DatasetColumnKind[] = ['Text', 'Number', 'Date', 'Bool', 'Key'];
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

  const label = source.label !== null && source.label.length > 0 ? source.label : `${source.templateCode}.${source.tableCode}`;
  return `${String(ordinal)}. ${label}`;
}

type PickKeys = { readonly shiftKey: boolean; readonly ctrlKey: boolean; readonly metaKey: boolean };

/**
 * Дії рядка. Обʼєкт один на все життя матриці (функції всередині звертаються до свіжого стану через посилання) — тому
 * рядок, у якому нічого не змінилося, не перемальовується.
 */
interface RowApi {
  readonly pick: (cell: CellRef, keys: PickKeys) => void;
  readonly cellKey: (event: KeyboardEvent<HTMLElement>, row: number, source: number) => void;
  readonly updateKind: (code: string, kind: DatasetColumnKind) => void;
  readonly move: (code: string, toIndex: number) => void;
  readonly remove: (code: string) => void;
  readonly dragStart: (event: DragEvent<HTMLElement>, code: string) => void;
  readonly dragEnd: () => void;
  readonly dragOver: (event: DragEvent<HTMLElement>, row: number) => void;
  readonly drop: (event: DragEvent<HTMLElement>, row: number) => void;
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

interface RowProps {
  readonly column: DatasetColumnSpec;
  readonly rowIndex: number;
  readonly isLast: boolean;
  readonly readOnly: boolean;
  /** Відповідність колонки в кожному джерелі за порядком; `undefined` — не задано. */
  readonly maps: readonly (DatasetMapSpec | undefined)[];
  readonly titles: readonly string[];
  readonly selection: SelectionStore;
  readonly dropTarget: boolean;
  readonly api: RowApi;
}

function sameItems<T>(a: readonly T[], b: readonly T[]): boolean {
  return a.length === b.length && a.every((item, index) => item === b[index]);
}

/**
 * Рядок матриці. ⚠ Швидкість: у рядку — випадний список типу й по кнопці на джерело; на наборі з двох сотень колонок
 * перемальовування всіх рядків на кожне натискання клавіші давало помітну затримку вводу. Рядок перемальовується лише
 * тоді, коли змінилося щось його власне.
 */
const MatrixRow = memo(
  function MatrixRow({ column, rowIndex, isLast, readOnly, maps, titles, selection, dropTarget, api }: RowProps): JSX.Element {
    const selectedSources = useSyncExternalStore(selection.subscribe, () => selection.get(column.code));
    const picked = selectedSources.length === 0 ? [] : selectedSources.split(',');
    return (
      <Table.Tr
        {...(dropTarget ? { bg: 'var(--mantine-primary-color-light)' } : {})}
        onDragOver={(event) => api.dragOver(event, rowIndex)}
        onDrop={(event) => api.drop(event, rowIndex)}
      >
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
                data-matrix-cell={`${String(rowIndex)}:${String(index + 1)}`}
                onClick={(event) => api.pick(cell, event)}
                onKeyDown={(event) => api.cellKey(event, rowIndex, index + 1)}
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
                disabled={rowIndex === 0}
                aria-label={t('reportDatasets.matrix.moveUp', { column: column.code })}
                onClick={() => api.move(column.code, rowIndex - 1)}
              >
                <span aria-hidden="true">↑</span>
              </ActionIcon>
              <ActionIcon
                variant="subtle"
                color="gray"
                disabled={isLast}
                aria-label={t('reportDatasets.matrix.moveDown', { column: column.code })}
                onClick={() => api.move(column.code, rowIndex + 1)}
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
    before.rowIndex === after.rowIndex &&
    before.isLast === after.isLast &&
    before.readOnly === after.readOnly &&
    before.selection === after.selection &&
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
 * Матриця відповідностей (PLAN.md 7.3): рядки — колонки набору, стовпці — джерела, клітинка — як колонка береться з
 * джерела. Незаповнена клітинка позначена. Клік виділяє клітинку; редагує її бічна панель сторінки.
 *
 * Кілька клітинок: Shift + клік — прямокутник від виділеної, Ctrl + клік — додати чи зняти одну; стрілки ведуть
 * клітинками, Shift + стрілка тягне прямокутник. Ctrl+C кладе виділення в буфер написами матриці (рядки й табуляція),
 * Ctrl+V розбирає такий самий текст назад у відповідності, Delete очищує виділені клітинки. Рядок перетягують за
 * ручку; кнопки «вище / нижче» лишаються — це шлях для клавіатури.
 *
 * ⚠ Звичайна таблиця, не сітка `@revolist/react-datagrid` (PLAN.md 7.8): віртуальної прокрутки немає. Матриця — десятки
 * рядків, а таблиця дає заголовки рядків і стовпців читачеві екрана без власної обвʼязки.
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
}): JSX.Element {
  const root = useRef<HTMLDivElement>(null);
  const [dragCode, setDragCode] = useState<string | null>(null);
  const [dropRow, setDropRow] = useState<number | null>(null);
  /** Скільки клітинок останньої вставки пропущено (посилання на приєднання, якого в джерелі немає); 0 — нічого. */
  const [pasteSkipped, setPasteSkipped] = useState(0);
  const cells = liveCells(spec, selection ?? (selected === null ? [] : [selected]));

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

  const cellKey = (event: KeyboardEvent<HTMLElement>, row: number, source: number): void => {
    const step =
      event.key === 'ArrowUp' ? [-1, 0] : event.key === 'ArrowDown' ? [1, 0] : event.key === 'ArrowLeft' ? [0, -1] : event.key === 'ArrowRight' ? [0, 1] : null;
    if (step !== null) {
      const nextRow = row + (step[0] ?? 0);
      const nextSource = source + (step[1] ?? 0);
      const column = spec.columns[nextRow];
      const target = root.current?.querySelector<HTMLElement>(`[data-matrix-cell="${String(nextRow)}:${String(nextSource)}"]`);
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

  const titles = useMemo(() => spec.sources.map((_, index) => sourceTitle(spec, index + 1)), [spec]);
  const [selectionStore] = useState(createSelectionStore);
  useLayoutEffect(() => {
    const byColumn = new Map<string, string>();
    for (const cell of cells) {
      const before = byColumn.get(cell.column);
      byColumn.set(cell.column, before === undefined ? String(cell.source) : `${before},${String(cell.source)}`);
    }

    selectionStore.set(byColumn);
  });

  // Свіжі дії цього малювання — за посиланням: сам `api` не змінюється, тож рядки не перемальовуються через нього.
  const latest = useRef({ pick, cellKey, onUpdateColumn, onMoveColumn, onRemoveColumn, dragCode });
  useLayoutEffect(() => {
    latest.current = { pick, cellKey, onUpdateColumn, onMoveColumn, onRemoveColumn, dragCode };
  });
  const api = useMemo<RowApi>(
    () => ({
      pick: (cell, keys) => latest.current.pick(cell, keys),
      cellKey: (event, row, source) => latest.current.cellKey(event, row, source),
      updateKind: (columnCode, kind) => latest.current.onUpdateColumn(columnCode, { kind }),
      move: (columnCode, toIndex) => latest.current.onMoveColumn(columnCode, toIndex),
      remove: (columnCode) => latest.current.onRemoveColumn(columnCode),
      dragStart: (event, columnCode) => {
        event.dataTransfer.effectAllowed = 'move';
        event.dataTransfer.setData('text/plain', columnCode);
        setDragCode(columnCode);
      },
      dragEnd: () => {
        setDragCode(null);
        setDropRow(null);
      },
      dragOver: (event, row) => {
        if (latest.current.dragCode !== null) {
          event.preventDefault();
          setDropRow(row);
        }
      },
      drop: (event, row) => {
        const moved = latest.current.dragCode;
        if (moved !== null) {
          event.preventDefault();
          latest.current.onMoveColumn(moved, row);
          setDragCode(null);
          setDropRow(null);
        }
      },
    }),
    [],
  );

  // Таблиця — той самий елемент, доки не змінилися її власні дані: зміна виділення чи стану сторінки її не чіпає.
  const table = useMemo(
    () => (
      <Table.ScrollContainer minWidth={480}>
        <Table withTableBorder withColumnBorders verticalSpacing={4} data-dataset-matrix="">
          <Table.Thead>
            <Table.Tr>
              <Table.Th scope="col">{t('reportDatasets.matrix.column')}</Table.Th>
              <Table.Th scope="col">{t('reportDatasets.matrix.kind')}</Table.Th>
              {spec.sources.map((_, index) => (
                <Table.Th
                  key={index}
                  scope="col"
                  {...(highlightSource === index + 1 ? { bg: 'var(--mantine-primary-color-light)', 'data-matrix-picked': '' } : {})}
                >
                  {titles[index]}
                </Table.Th>
              ))}
              {!readOnly && <Table.Th scope="col">{t('reportDatasets.matrix.actions')}</Table.Th>}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {spec.columns.map((column, rowIndex) => (
              <MatrixRow
                key={column.code}
                column={column}
                rowIndex={rowIndex}
                isLast={rowIndex === spec.columns.length - 1}
                readOnly={readOnly}
                maps={spec.sources.map((_, index) => mapOf(spec, { column: column.code, source: index + 1 }))}
                titles={titles}
                selection={selectionStore}
                dropTarget={dragCode !== null && dropRow === rowIndex}
                api={api}
              />
            ))}
            {spec.columns.length === 0 && (
              <Table.Tr>
                <Table.Td colSpan={spec.sources.length + (readOnly ? 2 : 3)}>
                  <Text size="sm" c="dimmed">
                    {t('reportDatasets.matrix.noColumns')}
                  </Text>
                </Table.Td>
              </Table.Tr>
            )}
          </Table.Tbody>
          {!readOnly && <AddColumnRow columns={spec.columns} span={spec.sources.length + 1} onAdd={onAddColumn} />}
        </Table>
      </Table.ScrollContainer>
    ),
    [spec, titles, readOnly, highlightSource, dragCode, dropRow, api, selectionStore, onAddColumn],
  );

  return (
    <Stack
      gap="xs"
      ref={root}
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
