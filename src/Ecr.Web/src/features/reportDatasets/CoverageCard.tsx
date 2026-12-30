import type { JSX } from 'react';
import { Badge, Button, Card, Group, List, Stack, Table, Text, Title } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { periodNameOfKinds } from '@/features/documents/documentPeriod';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatDateTime } from '@/shared/format/datetime';
import {
  fetchOutOfRangeRows,
  useDatasetCoverage,
  useDatasetRangeCheck,
  type DatasetCoverageItem,
  type DatasetOutOfRangeRows,
} from './api';
import { diagnosticPlace, diagnosticText } from './diagnosticText';
import { PartLoading } from './PartLoading';
import type { DatasetSpec } from './draftModel';
import { sourceTitle } from './MappingMatrix';

function OutOfRangeTable({
  rows,
  spec,
}: {
  readonly rows: readonly DatasetOutOfRangeRows[];
  readonly spec: DatasetSpec;
}): JSX.Element {
  // F392: one line for a source; its periods and their rows stand in it, one under another.
  const sources = [...new Set(rows.map((row) => row.sourceOrdinal))];

  return (
    <Table.ScrollContainer minWidth={480}>
      <Table withTableBorder verticalSpacing="xs">
        <Table.Thead>
          <Table.Tr>
            <Table.Th scope="col">{t('reportDatasets.sources.col.source')}</Table.Th>
            <Table.Th scope="col">{t('reportDatasets.coverage.month')}</Table.Th>
            <Table.Th scope="col">{t('reportDatasets.coverage.rows')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {sources.map((source) => {
            const own = rows.filter((row) => row.sourceOrdinal === source);

            return (
              <Table.Tr key={source}>
                <Table.Th scope="row">{sourceTitle(spec, source)}</Table.Th>
                <Table.Td>
                  {own.map((row) => (
                    <div key={row.periodKey}>{periodNameOfKinds(row.periodKey, row.periodKinds)}</div>
                  ))}
                </Table.Td>
                <Table.Td>
                  {own.map((row) => (
                    <div key={row.periodKey}>{row.rows}</div>
                  ))}
                </Table.Td>
              </Table.Tr>
            );
          })}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}

function levelColor(level: DatasetCoverageItem['level']): string {
  return level === 'Error' ? 'statusError' : level === 'Warning' ? 'statusWarning' : 'statusInfo';
}

function levelLabel(level: DatasetCoverageItem['level']): string {
  switch (level) {
    case 'Error':
      return t('reportDatasets.check.level.error');
    case 'Warning':
      return t('reportDatasets.check.level.warning');
    case 'Info':
      return t('reportDatasets.check.level.info');
  }
}

/**
 * Coverage (PLAN.md 6.2): whether the ACTIVE dataset revision keeps up with the templates — a new template version without a source, new or
 * vanished table columns. The second part, on demand, because it reads data: periods where rows exist but the source bounds do not
 * take them into the dataset («data outside the bound»).
 *
 * ⚠ Both parts are about the published revision, not the draft on screen: the draft is checked by «Check».
 */
export function CoverageCard({
  datasetId,
  spec,
}: {
  readonly datasetId: number;
  /** Description of the ACTIVE revision: source numbers in the server response are its own, not the draft's. */
  readonly spec: DatasetSpec;
}): JSX.Element {
  const coverage = useDatasetCoverage(datasetId, true);
  const outOfRange = useMutation({ mutationFn: () => fetchOutOfRangeRows(datasetId), meta: { handled: true } });
  const outOfRangeLoading = usePendingLoading(outOfRange.isPending);
  const nightly = useDatasetRangeCheck(datasetId);
  // A manual check is fresher than the nightly one: while its result is present, the nightly summary is not shown.
  const manual = outOfRange.isPending ? undefined : outOfRange.data;
  const items = coverage.data ?? [];

  return (
    <Card withBorder data-dataset-coverage="">
      <Stack gap="sm">
        <Title order={2} size="h4">
          {t('reportDatasets.coverage.title')}
        </Title>
        <Text size="sm" c="dimmed">
          {t('reportDatasets.coverage.lead')}
        </Text>
        <ErrorAlert error={coverage.error} onRetry={() => void coverage.refetch()} />
        {coverage.isPending && <PartLoading />}
        {coverage.data !== undefined && items.length === 0 && <Text size="sm">{t('reportDatasets.coverage.clean')}</Text>}
        {items.length > 0 && (
          <List spacing="xs" size="sm" listStyleType="none">
            {items.map((item, index) => {
              const place = diagnosticPlace(item);
              return (
                <List.Item key={index}>
                  <Group gap="xs" wrap="nowrap" align="flex-start">
                    <Badge variant="light" size="sm" color={levelColor(item.level)} style={{ flexShrink: 0 }}>
                      {levelLabel(item.level)}
                    </Badge>
                    <Text size="sm">
                      {place.length > 0 && <strong>{`${place}: `}</strong>}
                      {diagnosticText(item)}
                    </Text>
                  </Group>
                </List.Item>
              );
            })}
          </List>
        )}

        <Group>
          <Button
            size="xs"
            variant="default"
            loading={outOfRangeLoading}
            onClick={() => {
              if (!outOfRange.isPending) {
                outOfRange.mutate();
              }
            }}
          >
            {t('reportDatasets.coverage.outOfRange')}
          </Button>
        </Group>
        <ErrorAlert error={outOfRange.error} />
        {manual !== undefined && manual.length === 0 && (
          <Text size="sm">{t('reportDatasets.coverage.outOfRangeNone')}</Text>
        )}
        {manual !== undefined && manual.length > 0 && <OutOfRangeTable rows={manual} spec={spec} />}
        {manual === undefined && nightly.data !== undefined && (
          <Stack gap="xs" data-dataset-range-check="">
            <Text size="sm">
              {nightly.data.checkedAt == null
                ? t('reportDatasets.coverage.nightlyNever')
                : nightly.data.rows.length === 0
                  ? t('reportDatasets.coverage.nightlyClean', { at: formatDateTime(nightly.data.checkedAt) })
                  : t('reportDatasets.coverage.nightlyFound', { at: formatDateTime(nightly.data.checkedAt) })}
            </Text>
            {nightly.data.rows.length > 0 && <OutOfRangeTable rows={nightly.data.rows} spec={spec} />}
            {nightly.data.truncated && <Text size="sm">{t('reportDatasets.coverage.nightlyTruncated')}</Text>}
          </Stack>
        )}
      </Stack>
    </Card>
  );
}
