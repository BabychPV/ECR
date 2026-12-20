import { useState, type JSX } from 'react';
import {
  Alert,
  Badge,
  Group,
  ScrollArea,
  Skeleton,
  Stack,
  Table,
  Text,
  TextInput,
  useComputedColorScheme,
} from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import type { TableDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { themeSurface } from '@/shared/theme/theme';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import type { ConditionalRule } from './conditionalFormat';
import { conditionalFormatsKey, getConditionalFormats } from './conditionalFormatApi';
import { dataTypeLabel, rowKindLabel } from './enumLabels';
import { previewHeaderRows } from './headerGroupTree';
import { buildTablePreview, cellLook, previewCellLook, type PreviewColumn } from './tablePreviewModel';

/** A short note on the rule. ⚠ The keys are literals (the catalog guard sees them in the code). */
function ruleSummary(rule: ConditionalRule): string {
  switch (rule.operator) {
    case 'gt':
      return `${t('conditionalFormat.op.gt')} ${rule.value}`;
    case 'ge':
      return `${t('conditionalFormat.op.ge')} ${rule.value}`;
    case 'lt':
      return `${t('conditionalFormat.op.lt')} ${rule.value}`;
    case 'le':
      return `${t('conditionalFormat.op.le')} ${rule.value}`;
    case 'eq':
      return `${t('conditionalFormat.op.eq')} ${rule.value}`;
    case 'ne':
      return `${t('conditionalFormat.op.ne')} ${rule.value}`;
    case 'between':
      return `${t('conditionalFormat.op.between')} ${rule.value} – ${rule.valueTo}`;
    case 'empty':
      return t('conditionalFormat.op.empty');
    case 'notEmpty':
      return t('conditionalFormat.op.notEmpty');
  }
}

function ColumnRules({ column, surface }: { column: PreviewColumn; surface: string }): JSX.Element {
  if (column.rules.length === 0) {
    return (
      <Text size="xs" c="dimmed">
        {t('tablePreview.noRules')}
      </Text>
    );
  }

  return (
    <Stack gap="xs" data-preview-rules={column.code}>
      {column.rules.map((rule, index) => (
        <Text key={index} size="xs" px="xs" style={cellLook(rule, surface)}>
          {ruleSummary(rule)}
        </Text>
      ))}
    </Stack>
  );
}

/**
 * Попередній перегляд таблиці шаблону (`ФВ-2.6`): порядок колонок і рядків,
 * типи, одиниці та умовне форматування (`ФВ-2.7`) — так, як їх покаже
 * document. ⛔ Read-only: saves nothing.
 *
 * A sample value is put into every cell, and each column colours it
 * with its first rule that fired — this shows how the rules will lie on
 * real data, without a document.
 *
 * ⚠ A lazy chunk: the version page loads it only when the dialog is opened.
 */
export function TablePreview({
  templateVersionId,
  table,
}: {
  readonly templateVersionId: number;
  readonly table: Pick<TableDto, 'columns' | 'rows' | 'layoutKind'> & Partial<Pick<TableDto, 'headerGroups'>>;
}): JSX.Element {
  const [sample, setSample] = useState('');
  const scheme = useComputedColorScheme('light');
  const surface = themeSurface[scheme].body;

  const rules = useQuery({
    // The same key and call as in the rule editor: one cache, one source.
    queryKey: conditionalFormatsKey(templateVersionId),
    queryFn: () => getConditionalFormats(templateVersionId),
  });

  if (rules.error !== null) {
    return <ErrorAlert error={rules.error} onRetry={() => void rules.refetch()} />;
  }

  if (rules.isPending) {
    return <Skeleton height={160} radius="sm" data-table-preview="pending" />;
  }

  const model = buildTablePreview(table, rules.data.rules, localized);
  const value = sample.trim().length === 0 ? null : sample;
  // Group headings: rows above the column row; without groups — empty, the header as it was.
  const groupRows = previewHeaderRows(
    table.headerGroups,
    model.columns.map((column) => table.columns.find((item) => item.code === column.code)?.headerGroupId),
    (group) => localized(group.labelL10n) || group.code,
  );

  return (
    <Stack gap="sm">
      <Text size="sm" c="dimmed">
        {t('tablePreview.hint')}
      </Text>

      <TextInput
        label={t('tablePreview.sample')}
        description={t('tablePreview.sampleHint')}
        value={sample}
        onChange={(event) => setSample(event.currentTarget.value)}
      />

      {table.layoutKind === 'MonthsInColumns' && <Alert color="statusInfo">{t('tablePreview.monthsInColumns')}</Alert>}
      {table.layoutKind === 'MonthsInRows' && <Alert color="statusInfo">{t('tablePreview.monthsInRows')}</Alert>}

      {model.columns.length === 0 ? (
        <Text size="sm">{t('tablePreview.noColumns')}</Text>
      ) : (
        <ScrollArea type="auto">
          <Table withTableBorder withColumnBorders aria-label={t('tablePreview.tableLabel')}>
            <Table.Thead>
              {groupRows.map((cells, level) => (
                <Table.Tr key={`group-${String(level)}`} data-preview-group-row={level}>
                  {level === 0 && <Table.Th rowSpan={groupRows.length + 3}>{t('tablePreview.row')}</Table.Th>}
                  {cells.map((cell, index) => (
                    <Table.Th key={index} colSpan={cell.span} ta="center" data-preview-group={cell.label ?? undefined}>
                      {cell.label}
                    </Table.Th>
                  ))}
                </Table.Tr>
              ))}
              <Table.Tr>
                {groupRows.length === 0 && <Table.Th rowSpan={3}>{t('tablePreview.row')}</Table.Th>}
                {model.columns.map((column) => (
                  <Table.Th
                    key={column.code}
                    data-preview-column={column.code}
                    style={column.widthPx === null ? undefined : { minWidth: column.widthPx }}
                  >
                    {column.label}
                    {column.isRequired && (
                      <Text span c="statusError" aria-label={t('tablePreview.required')}>
                        {' *'}
                      </Text>
                    )}
                  </Table.Th>
                ))}
              </Table.Tr>
              <Table.Tr>
                {model.columns.map((column) => (
                  <Table.Th key={column.code} fw="normal">
                    <Group gap="xs" wrap="nowrap">
                      <Text size="xs" c="dimmed">
                        {dataTypeLabel(column.dataType)}
                        {column.unitSymbol === null ? '' : `, ${column.unitSymbol}`}
                      </Text>
                      {column.isReadOnly && (
                        <Badge size="xs" variant="light">
                          {t('tablePreview.readOnly')}
                        </Badge>
                      )}
                    </Group>
                  </Table.Th>
                ))}
              </Table.Tr>
              <Table.Tr>
                {model.columns.map((column) => (
                  <Table.Th key={column.code} fw="normal">
                    <ColumnRules column={column} surface={surface} />
                  </Table.Th>
                ))}
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {model.rows.length === 0 ? (
                <Table.Tr>
                  <Table.Td>
                    <Text size="xs" c="dimmed">
                      {t('tablePreview.newRow')}
                    </Text>
                  </Table.Td>
                  {model.columns.map((column) => (
                    <Table.Td key={column.code} style={previewCellLook(column, value, surface)}>
                      {value ?? ''}
                    </Table.Td>
                  ))}
                </Table.Tr>
              ) : (
                model.rows.map((row) => (
                  <Table.Tr key={row.rowKey} data-preview-row={row.rowKey}>
                    <Table.Td
                      style={{ paddingInlineStart: `calc(var(--mantine-spacing-md) * ${String(row.depth + 1)})` }}
                    >
                      <Text size="sm">{row.label}</Text>
                      <Text size="xs" c="dimmed">
                        {rowKindLabel(row.rowKind)}
                      </Text>
                    </Table.Td>
                    {model.columns.map((column) => (
                      <Table.Td
                        key={column.code}
                        data-preview-cell={`${row.rowKey}:${column.code}`}
                        style={previewCellLook(column, value, surface)}
                      >
                        {value ?? ''}
                      </Table.Td>
                    ))}
                  </Table.Tr>
                ))
              )}
            </Table.Tbody>
          </Table>
        </ScrollArea>
      )}

      {model.rows.length === 0 && model.columns.length > 0 && (
        <Text size="xs" c="dimmed">
          {t('tablePreview.noRows')}
        </Text>
      )}
      {model.hiddenColumns > 0 && (
        <Text size="xs" c="dimmed">
          {t('tablePreview.hiddenColumns', { count: model.hiddenColumns })}
        </Text>
      )}
      {model.truncatedRows > 0 && (
        <Text size="xs" c="dimmed">
          {t('tablePreview.truncated', { shown: model.rows.length, more: model.truncatedRows })}
        </Text>
      )}
      {model.ignoredRules > 0 && (
        <Text size="xs" c="dimmed">
          {t('tablePreview.ignoredRules', { count: model.ignoredRules })}
        </Text>
      )}
    </Stack>
  );
}
