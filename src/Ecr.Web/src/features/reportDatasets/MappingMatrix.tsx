import { useRef, useState, type JSX, type KeyboardEvent } from 'react';
import { ActionIcon, Button, Group, Select, Stack, Table, Text, TextInput, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import {
  hasColumn,
  isValidCode,
  mapOf,
  mapText,
  type CellRef,
  type DatasetColumnKind,
  type DatasetColumnSpec,
  type DatasetSpec,
} from './draftModel';
import { copyText, liveCells, pasteChanges, rectangle, sameCell, toggleCell, type MapChange } from './matrixSelection';

const ColumnKinds: readonly DatasetColumnKind[] = ['Text', 'Number', 'Date', 'Bool', 'Key'];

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
export function MappingMatrix({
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
  const [newCode, setNewCode] = useState('');
  const [newKind, setNewKind] = useState<DatasetColumnKind>('Text');
  const code = newCode.trim();
  const taken = hasColumn(spec, code);
  const canAdd = isValidCode(code) && !taken;
  const root = useRef<HTMLDivElement>(null);
  const [dragCode, setDragCode] = useState<string | null>(null);
  const [dropRow, setDropRow] = useState<number | null>(null);
  const cells = liveCells(spec, selection ?? (selected === null ? [] : [selected]));

  const pick = (cell: CellRef, keys: { readonly shiftKey: boolean; readonly ctrlKey: boolean; readonly metaKey: boolean }): void => {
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

  const add = (): void => {
    if (!canAdd) {
      return;
    }

    onAddColumn({ code, kind: newKind });
    setNewCode('');
  };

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
        const changes = pasteChanges(spec, event.clipboardData.getData('text/plain'), cells);
        if (changes.length > 0) {
          onMapsChange(changes);
        }
      }}
    >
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
                  {sourceTitle(spec, index + 1)}
                </Table.Th>
              ))}
              {!readOnly && <Table.Th scope="col">{t('reportDatasets.matrix.actions')}</Table.Th>}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {spec.columns.map((column, rowIndex) => (
              <Table.Tr
                key={column.code}
                {...(dragCode !== null && dropRow === rowIndex ? { bg: 'var(--mantine-primary-color-light)' } : {})}
                onDragOver={(event) => {
                  if (dragCode !== null) {
                    event.preventDefault();
                    setDropRow(rowIndex);
                  }
                }}
                onDrop={(event) => {
                  if (dragCode !== null) {
                    event.preventDefault();
                    onMoveColumn(dragCode, rowIndex);
                    setDragCode(null);
                    setDropRow(null);
                  }
                }}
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
                        onDragStart={(event) => {
                          event.dataTransfer.effectAllowed = 'move';
                          event.dataTransfer.setData('text/plain', column.code);
                          setDragCode(column.code);
                        }}
                        onDragEnd={() => {
                          setDragCode(null);
                          setDropRow(null);
                        }}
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
                    data={ColumnKinds.map((kind) => ({ value: kind, label: kind }))}
                    value={column.kind}
                    onChange={(value) => onUpdateColumn(column.code, { kind: kindOf(value) })}
                  />
                </Table.Td>
                {spec.sources.map((_, index) => {
                  const cell: CellRef = { column: column.code, source: index + 1 };
                  const map = mapOf(spec, cell);
                  const isSelected = cells.some((item) => sameCell(item, cell));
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
                          source: sourceTitle(spec, index + 1),
                          value: text,
                        })}
                        data-matrix-cell={`${String(rowIndex)}:${String(index + 1)}`}
                        onClick={(event) => pick(cell, event)}
                        onKeyDown={(event) => cellKey(event, rowIndex, index + 1)}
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
                        onClick={() => onMoveColumn(column.code, rowIndex - 1)}
                      >
                        <span aria-hidden="true">↑</span>
                      </ActionIcon>
                      <ActionIcon
                        variant="subtle"
                        color="gray"
                        disabled={rowIndex === spec.columns.length - 1}
                        aria-label={t('reportDatasets.matrix.moveDown', { column: column.code })}
                        onClick={() => onMoveColumn(column.code, rowIndex + 1)}
                      >
                        <span aria-hidden="true">↓</span>
                      </ActionIcon>
                      <ActionIcon
                        variant="subtle"
                        color="statusError"
                        aria-label={t('reportDatasets.matrix.remove', { column: column.code })}
                        onClick={() => onRemoveColumn(column.code)}
                      >
                        <span aria-hidden="true">×</span>
                      </ActionIcon>
                    </Group>
                  </Table.Td>
                )}
              </Table.Tr>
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
          {!readOnly && (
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
                    data={ColumnKinds.map((kind) => ({ value: kind, label: kind }))}
                    value={newKind}
                    onChange={(value) => setNewKind(kindOf(value))}
                  />
                </Table.Td>
                <Table.Td colSpan={spec.sources.length + 1}>
                  <Button size="xs" variant="default" disabled={!canAdd} onClick={add}>
                    {t('reportDatasets.matrix.addColumn')}
                  </Button>
                </Table.Td>
              </Table.Tr>
            </Table.Tfoot>
          )}
        </Table>
      </Table.ScrollContainer>
      {onSelectionChange !== undefined && (
        <Text size="xs" c="dimmed" role="status" data-matrix-status="">
          {cells.length > 1 ? t('reportDatasets.matrix.selectedCount', { count: cells.length }) : t('reportDatasets.matrix.hint')}
        </Text>
      )}
    </Stack>
  );
}
