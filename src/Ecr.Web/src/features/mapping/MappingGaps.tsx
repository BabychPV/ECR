import type { JSX } from 'react';
import { Badge, Stack, Table, Text, Title } from '@mantine/core';
import type { MappingPreview } from '@/api/types';
import { brokenMaps, hasNoGaps } from './api';
import { outcomeLabel } from './outcome';
import { gapsView } from './paused';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';

/**
 * Mapping gaps — the main part of the preview (`FR-13.14`).
 *
 * ⛔ Gaps stand **before** the list of successful links, not after. A preview
 * that begins with what matched answers a question nobody
 * asks: a healthy mapping is not looked into. It is opened when the numbers
 * are not right — and then three answers are needed: what lands nowhere, what has no
 * data, and which column has nothing behind it.
 *
 * ⚠ An empty gap list also has a look: without an explicit "no gaps"
 * emptiness would read as "the check did not run" (`FR-14.22`).
 */
export function MappingGaps({ preview }: { readonly preview: MappingPreview }): JSX.Element {
  // ⚠ Gaps — only for active mappings: a paused one writes nothing, and
  // this is a human decision, not a defect (`BE-27`). See `paused.tsx`.
  const gaps = gapsView(preview);
  const broken = brokenMaps(gaps.fields);

  if (hasNoGaps(gaps)) {
    return (
      <Stack gap="xs" mb="lg">
        <Title order={2} size="h4">
          {t('mapping.gaps')}
        </Title>
        <Text c="dimmed">{t('mapping.noGaps')}</Text>
      </Stack>
    );
  }

  return (
    <Stack gap="lg" mb="lg">
      <Title order={2} size="h4">
        {t('mapping.gaps')}
      </Title>

      {broken.length > 0 && (
        <Stack gap="xs">
          <Title order={3} size="h5">
            {t('mapping.broken')}
          </Title>

          {/* ⛔ The most expensive row of the list. `NoData` is a typo in the
              AF path: collection is "successful", zero points, and in the run log it
              is indistinguishable from a healthy one (ІНТ-3.3). */}
          <Text size="sm" c="dimmed">
            {t('mapping.brokenHint')}
          </Text>

          <Table striped highlightOnHover>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('mapping.field')}</Table.Th>
                <Table.Th>{t('mapping.target')}</Table.Th>
                <Table.Th>{t('mapping.outcome')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {broken.map((field) => (
                <Table.Tr key={field.fieldMapId}>
                  <Table.Td>{field.sourceField}</Table.Td>
                  <Table.Td>{target(field.targetRowKey, field.targetColumnCode)}</Table.Td>
                  <Table.Td>
                    <Badge color="statusError" variant="light">
                      {outcomeLabel(field.outcome)}
                    </Badge>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Stack>
      )}

      {gaps.unmappedSourceFields.length > 0 && (
        <Stack gap="xs">
          <Title order={3} size="h5">
            {t('mapping.unmapped')}
          </Title>
          <Text size="sm" c="dimmed">
            {t('mapping.unmappedHint')}
          </Text>

          <Table striped highlightOnHover>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('mapping.field')}</Table.Th>
                <Table.Th>{t('mapping.points')}</Table.Th>
                <Table.Th>{t('mapping.lastSeen')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {gaps.unmappedSourceFields.map((field) => (
                <Table.Tr key={field.sourcePath}>
                  <Table.Td>{field.sourcePath}</Table.Td>
                  <Table.Td>{field.pointCount}</Table.Td>
                  {/* ⚠ `precise`: this column exists to compare the last
                      label with when the point was due. Without seconds two different
                      labels within one minute look identical — i.e. the
                      gap this table is opened for disappears from
                      the screen. */}
                  <Table.Td>
                    <Timestamp value={field.lastSeenUtc} precise />
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Stack>
      )}

      {gaps.uncoveredColumns.length > 0 && (
        <Stack gap="xs">
          <Title order={3} size="h5">
            {t('mapping.uncovered')}
          </Title>

          {/* ⚠ "Filled in by a person" is a legitimate answer. A column into which one can neither
              type by hand nor calculate will never get a value,
              and it is exactly the one that comes first in the list. */}
          <Text size="sm" c="dimmed">
            {t('mapping.uncoveredHint')}
          </Text>

          <Table striped highlightOnHover>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('mapping.column')}</Table.Th>
                <Table.Th>{t('mapping.fill')}</Table.Th>
                <Table.Th>{t('mapping.required')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {gaps.uncoveredColumns.map((column) => (
                <Table.Tr key={column.columnDefId}>
                  <Table.Td>
                    {column.code}
                    <Text size="xs" c="dimmed">
                      {column.header ?? column.code}
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    <Badge color={column.isUnfillable ? 'statusError' : 'gray'} variant="light">
                      {/* ⚠ Two `t` calls, not one with a ternary key:
                          an assembled key is invisible to the catalogue guard
                          (`D2-172`). */}
                      {column.isUnfillable ? t('mapping.unfillable') : t('mapping.manual')}
                    </Badge>
                  </Table.Td>
                  <Table.Td>{column.isRequired ? t('mapping.yes') : t('mapping.no')}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Stack>
      )}
    </Stack>
  );
}

/** Destination address as a single line; `—` if there is no address. */
export function target(rowKey: string | null, columnCode: string | null): string {
  if (rowKey === null && columnCode === null) {
    return '—';
  }

  return `${rowKey ?? '?'} · ${columnCode ?? '?'}`;
}
