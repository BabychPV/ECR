import { useState, type JSX } from 'react';
import { Alert, Button, Card, Group, NumberInput, Select, Stack, Table, Text, Title } from '@mantine/core';
import { useMutation, useQuery } from '@tanstack/react-query';
import { projectsQuery } from '@/features/projects/allProjects';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { previewDatasetDraft, type DatasetPreview } from './api';
import { isYearMonth, type DatasetSpec } from './draftModel';
import { sourceTitle } from './MappingMatrix';

/** Скільки рядків просить перегляд: достатньо, щоб побачити форму даних, і не вибірка всього набору. */
const PreviewTop = 200;

function monthOf(value: string | number): number | null {
  return typeof value === 'number' ? value : null;
}

function monthError(value: number | null): string | undefined {
  return value !== null && !isYearMonth(value) ? t('reportDatasets.sources.monthInvalid') : undefined;
}

/** Значення клітинки перегляду текстом: порожнє — видимою позначкою, решта — як прийшло. */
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
      <Table.ScrollContainer minWidth={640}>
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
 * Перегляд даних (PLAN.md 7.5): перші рядки набору для одного проєкту, за бажанням — у межах місяців і з одного
 * джерела. Показує ЗБЕРЕЖЕНУ чернетку (без неї — діючу редакцію), тому з незбереженими правками кнопка вимкнена.
 *
 * ⛔ Картку бачить лише той, хто має `ReportDataset.PreviewData` (сторінка її без права не монтує): перегляд читає
 * рядки повз права на окремі документи, і кожен виклик сервер пише в журнал безпеки — про це сказано на картці.
 * Рядки живуть лише в стані картки: у кеш запитів не кладуться і зникають разом із нею.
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
        <Group align="flex-start" wrap="wrap">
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
          <NumberInput
            label={t('reportDatasets.sources.from')}
            description={t('reportDatasets.sources.monthHint')}
            miw={130}
            allowDecimal={false}
            allowNegative={false}
            hideControls
            value={from ?? ''}
            error={monthError(from)}
            onChange={(value) => setFrom(monthOf(value))}
          />
          <NumberInput
            label={t('reportDatasets.sources.to')}
            miw={130}
            allowDecimal={false}
            allowNegative={false}
            hideControls
            value={to ?? ''}
            error={monthError(to)}
            onChange={(value) => setTo(monthOf(value))}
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
        </Group>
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
        {preview.data !== undefined && !preview.isPending && <PreviewTable preview={preview.data} />}
      </Stack>
    </Card>
  );
}
