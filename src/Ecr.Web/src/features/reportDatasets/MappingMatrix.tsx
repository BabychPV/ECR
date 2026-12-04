import { useState, type JSX } from 'react';
import { ActionIcon, Button, Group, Select, Table, Text, TextInput, UnstyledButton } from '@mantine/core';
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
 * ⚠ Перший зріз — звичайна таблиця: без віртуальної прокрутки, виділення кількох клітинок, вставки з буфера й
 * перетягування рядків (план кладе матрицю на сітку `@revolist/react-datagrid` — наступним зрізом). Порядок колонок
 * змінюють кнопками «вище / нижче».
 */
export function MappingMatrix({
  spec,
  selected,
  readOnly,
  onSelect,
  onAddColumn,
  onUpdateColumn,
  onRemoveColumn,
  onMoveColumn,
}: {
  readonly spec: DatasetSpec;
  readonly selected: CellRef | null;
  readonly readOnly: boolean;
  readonly onSelect: (cell: CellRef) => void;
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

  const add = (): void => {
    if (!canAdd) {
      return;
    }

    onAddColumn({ code, kind: newKind });
    setNewCode('');
  };

  return (
    <Table.ScrollContainer minWidth={480}>
      <Table withTableBorder withColumnBorders verticalSpacing={4} data-dataset-matrix="">
        <Table.Thead>
          <Table.Tr>
            <Table.Th scope="col">{t('reportDatasets.matrix.column')}</Table.Th>
            <Table.Th scope="col">{t('reportDatasets.matrix.kind')}</Table.Th>
            {spec.sources.map((_, index) => (
              <Table.Th key={index} scope="col">
                {sourceTitle(spec, index + 1)}
              </Table.Th>
            ))}
            {!readOnly && <Table.Th scope="col">{t('reportDatasets.matrix.actions')}</Table.Th>}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {spec.columns.map((column, rowIndex) => (
            <Table.Tr key={column.code}>
              <Table.Th scope="row">
                {/* Довгі коди (60+ знаків) переносяться: інакше таблиця ширша за екран і перша колонка тікає за край. */}
                <Text size="sm" ff="monospace" style={{ overflowWrap: 'anywhere' }}>
                  {column.code}
                </Text>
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
                const isSelected = selected?.column === cell.column && selected.source === cell.source;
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
                      onClick={() => onSelect(cell)}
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
  );
}
