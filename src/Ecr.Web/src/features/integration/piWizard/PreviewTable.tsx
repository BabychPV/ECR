import type { JSX } from 'react';
import { Table, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { cellText } from './wizardModel';

/**
 * Rows from PI (layout 11.12, screens 2–3): the first columns, the rest — "+ N cols". A long value is truncated with a hint
 * (`title`) and does not break the row.
 */
export function PreviewTable({
  columns,
  rows,
  maxColumns = 7,
  testId,
}: {
  readonly columns: readonly string[];
  readonly rows: readonly (readonly unknown[])[];
  readonly maxColumns?: number;
  readonly testId: string;
}): JSX.Element {
  const shown = columns.slice(0, maxColumns);
  const hidden = columns.length - shown.length;

  if (rows.length === 0) {
    return (
      <Text size="sm" c="dimmed" data-wizard-preview-empty={testId}>
        {t('piWizard.previewNoRows')}
      </Text>
    );
  }

  return (
    <Table.ScrollContainer minWidth={0} type="native">
      <Table striped={false} withRowBorders verticalSpacing="xs" data-wizard-preview={testId}>
        <Table.Thead>
          <Table.Tr>
            {shown.map((name) => (
              <Table.Th key={name}>
                <Text size="xs" c="dimmed" fw={500} truncate="end" title={name}>
                  {name}
                </Text>
              </Table.Th>
            ))}
            {hidden > 0 && <Table.Th />}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {rows.map((row, index) => (
            <Table.Tr key={index}>
              {shown.map((name, column) => {
                const text = cellText(row[column]);

                return (
                  <Table.Td key={name} maw={240}>
                    <Text size="sm" truncate="end" title={text} c={text === '—' ? 'dimmed' : 'inherit'}>
                      {text}
                    </Text>
                  </Table.Td>
                );
              })}
              {hidden > 0 && (
                <Table.Td>
                  {index === 0 && (
                    <Text size="sm" c="dimmed" span>
                      {t('piWizard.moreColumns', { count: String(hidden) })}
                    </Text>
                  )}
                </Table.Td>
              )}
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}
