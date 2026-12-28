import { useState, type JSX } from 'react';
import { Alert, Button, Card, Group, Select, Stack, Table, Text, Title } from '@mantine/core';
import { useMutation, useQuery } from '@tanstack/react-query';
import { projectsQuery } from '@/features/projects/allProjects';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { FieldRow } from '@/shared/ui/FieldRow';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { previewDatasetDraft, type DatasetPreview } from './api';
import { isYearMonth, type DatasetSpec } from './draftModel';
import { sourceTitle } from './MappingMatrix';
import { PreviewRebuildNotice } from './ViewsRebuildNotice';
import { YearMonthInput } from './YearMonthInput';

/** How many rows the preview asks for: enough to see the data shape, and not a sample of the whole dataset. */
const PreviewTop = 200;

function monthError(value: number | null): string | undefined {
  return value !== null && !isYearMonth(value) ? t('reportDatasets.sources.monthInvalid') : undefined;
}

/** A preview cell value as text: empty — with a visible marker, the rest — as it came. */
export function previewCellText(value: unknown): string {
  if (value === null || value === undefined) {
    return '∅';
  }

  return typeof value === 'object' ? JSON.stringify(value) : String(value as string | number | boolean);
}

function PreviewTable({ preview }: { readonly preview: DatasetPreview }): JSX.Element {
  if (preview.rows.length === 0) {
    return <Text size="sm">{t('reportDatasets.preview.noRows')}</Text>;
  }

  return (
    <Stack gap="xs">
      <Text size="sm" c="dimmed">
        {preview.rows.length >= PreviewTop
          ? t('reportDatasets.preview.firstRows', { count: preview.rows.length })
          : t('reportDatasets.preview.allRows', { count: preview.rows.length })}
      </Text>
      <Table.ScrollContainer minWidth={640} mah={480}>
        <Table withTableBorder withColumnBorders verticalSpacing="xs" data-dataset-preview="">
          <Table.Thead>
            <Table.Tr>
              {preview.columns.map((column) => (
                <Table.Th key={column} scope="col">
                  <Text size="xs" ff="monospace">
                    {column}
                  </Text>
                </Table.Th>
              ))}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {preview.rows.map((row, rowIndex) => (
              <Table.Tr key={rowIndex}>
                {preview.columns.map((column, columnIndex) => (
                  <Table.Td key={column}>
                    <Text size="xs">{previewCellText(row[columnIndex])}</Text>
                  </Table.Td>
                ))}
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </Stack>
  );
}

/**
 * Data preview (PLAN.md 7.5): the first rows of a dataset for one project, optionally within months and from one
 * source. Shows the SAVED draft (without it — the active revision), so with unsaved edits the button is disabled.
 *
 * ⛔ The card is seen only by one who has `ReportDataset.PreviewData` (the page does not mount it without the right): the preview reads
 * rows bypassing rights to individual documents, and the server writes each call to the security journal — the card says so.
 * Rows live only in the card state: they are not put into the query cache and disappear with it.
 */
export function DatasetPreviewPanel({
  datasetId,
  spec,
  dirty,
}: {
  readonly datasetId: number;
  readonly spec: DatasetSpec;
  readonly dirty: boolean;
}): JSX.Element {
  const projects = useQuery({ ...projectsQuery });
  const [projectId, setProjectId] = useState<number | null>(null);
  const [from, setFrom] = useState<number | null>(null);
  const [to, setTo] = useState<number | null>(null);
  const [source, setSource] = useState<number | null>(null);

  const preview = useMutation({
    mutationFn: () =>
      previewDatasetDraft(datasetId, { projectId, periodFrom: from, periodTo: to, sourceOrdinal: source, top: PreviewTop }),
    meta: { handled: true },
  });
  const previewLoading = usePendingLoading(preview.isPending);

  const monthsOk = monthError(from) === undefined && monthError(to) === undefined;

  return (
    <Card withBorder data-dataset-preview-panel="">
      <Stack gap="sm">
        <Title order={2} size="h4">
          {t('reportDatasets.preview.title')}
        </Title>
        <Text size="sm" c="dimmed">
          {t('reportDatasets.preview.notice')}
        </Text>
        <FieldRow gap="md">
          <Select
            label={t('reportDatasets.preview.project')}
            searchable
            miw={220}
            nothingFoundMessage={t('reportDatasets.pick.nothingFound')}
            data={[
              ...(projects.data?.items ?? []).map((project) => ({ value: String(project.id), label: project.code })),
              ...truncatedOption(projects.data),
            ]}
            value={projectId === null ? null : String(projectId)}
            error={projects.error ? t('reportDatasets.pick.loadFailed') : undefined}
            onChange={(value) => setProjectId(value === null ? null : Number(value))}
          />
          <YearMonthInput
            label={t('reportDatasets.sources.from')}
            description={t('reportDatasets.sources.monthHint')}
            miw={130}
            value={from}
            error={monthError(from)}
            onChange={(value) => setFrom(value)}
          />
          <YearMonthInput
            label={t('reportDatasets.sources.to')}
            miw={130}
            value={to}
            error={monthError(to)}
            onChange={(value) => setTo(value)}
          />
          <Select
            label={t('reportDatasets.preview.source')}
            miw={220}
            clearable
            placeholder={t('reportDatasets.preview.allSources')}
            data={spec.sources.map((_, index) => ({ value: String(index + 1), label: sourceTitle(spec, index + 1) }))}
            value={source === null ? null : String(source)}
            onChange={(value) => setSource(value === null ? null : Number(value))}
          />
        </FieldRow>
        {dirty && <Alert color="statusWarning">{t('reportDatasets.preview.saveFirst')}</Alert>}
        <Group>
          <Button
            variant="default"
            disabled={projectId === null || dirty || !monthsOk}
            loading={previewLoading}
            onClick={() => {
              if (!preview.isPending) {
                preview.mutate();
              }
            }}
          >
            {t('reportDatasets.preview.show')}
          </Button>
        </Group>
        <ErrorAlert error={preview.error} />
        {preview.data !== undefined && !preview.isPending && (
          <>
            <PreviewRebuildNotice state={preview.data} />
            <PreviewTable preview={preview.data} />
          </>
        )}
      </Stack>
    </Card>
  );
}
