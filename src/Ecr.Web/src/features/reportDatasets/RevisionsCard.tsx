import type { JSX } from 'react';
import { Badge, Card, Stack, Table, Text, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Timestamp } from '@/shared/ui/Timestamp';
import { stateBadgeProps } from './neutralBadge';
import { PartLoading } from './PartLoading';
import { useDatasetRevisions, type ReportDatasetRevision } from './api';

function statusLabel(status: ReportDatasetRevision['status']): string | null {
  switch (status) {
    case 'Draft':
      return t('reportDatasets.revisions.status.draft');
    case 'Published':
      return t('reportDatasets.revisions.status.published');
    case 'Superseded':
      return t('reportDatasets.revisions.status.superseded');
  }
}

function statusColor(status: ReportDatasetRevision['status']): string | null {
  return status === 'Published' ? 'statusSuccess' : status === 'Draft' ? 'statusWarning' : null;
}

/** Dataset revision history: number, state, when published and with what reason. The newest at the top. */
export function RevisionsCard({ datasetId }: { readonly datasetId: number }): JSX.Element {
  const revisions = useDatasetRevisions(datasetId);
  const rows = [...(revisions.data ?? [])].sort((a, b) => b.revision - a.revision);

  return (
    <Card withBorder data-dataset-revisions="">
      <Stack gap="sm">
        <Title order={2} size="h4">
          {t('reportDatasets.revisions.title')}
        </Title>
        <ErrorAlert error={revisions.error} onRetry={() => void revisions.refetch()} />
        {revisions.isPending && <PartLoading />}
        {revisions.data !== undefined && rows.length === 0 && (
          <Text size="sm" c="dimmed">
            {t('reportDatasets.revisions.none')}
          </Text>
        )}
        {rows.length > 0 && (
          <Table.ScrollContainer minWidth={480}>
            <Table withTableBorder verticalSpacing="xs">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th scope="col">{t('reportDatasets.col.revision')}</Table.Th>
                  <Table.Th scope="col">{t('reportDatasets.col.state')}</Table.Th>
                  <Table.Th scope="col">{t('reportDatasets.revisions.publishedAt')}</Table.Th>
                  <Table.Th scope="col">{t('reportDatasets.publish.reason')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {rows.map((row) => (
                  <Table.Tr key={row.revisionId}>
                    <Table.Th scope="row">{row.revision}</Table.Th>
                    <Table.Td>
                      <Badge {...stateBadgeProps(statusColor(row.status))}>
                        {statusLabel(row.status)}
                      </Badge>
                    </Table.Td>
                    <Table.Td>
                      <Timestamp value={row.publishedAt} />
                    </Table.Td>
                    <Table.Td>{row.publishReason ?? ''}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        )}
      </Stack>
    </Card>
  );
}
