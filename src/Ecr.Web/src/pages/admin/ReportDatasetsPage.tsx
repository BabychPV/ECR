import { useMemo, type JSX } from 'react';
import { Badge, Box, Stack } from '@mantine/core';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { DataTable } from '@/shared/ui/DataTable';
import type { DataTableColumn } from '@/shared/ui/DataTable/types';
import { FilterBar } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { useReportDatasets, type ReportDatasetListItem } from '@/features/reportDatasets/api';
import { datasetState, datasetViewName, filterDatasets, type DatasetListState } from '@/features/reportDatasets/listModel';

const StateColor: Record<DatasetListState, string> = {
  published: 'green',
  publishedWithDraft: 'yellow',
  draftOnly: 'gray',
  inactive: 'gray',
};

/** Підпис стану. ⛔ Ключі — літералами: сторож каталогу рядків бачить лише літерали. */
function stateLabel(state: DatasetListState): string {
  switch (state) {
    case 'published':
      return t('reportDatasets.state.published');
    case 'publishedWithDraft':
      return t('reportDatasets.state.publishedWithDraft');
    case 'draftOnly':
      return t('reportDatasets.state.draftOnly');
    case 'inactive':
      return t('reportDatasets.state.inactive');
  }
}

function columns(): DataTableColumn<ReportDatasetListItem>[] {
  return [
    {
      key: 'name',
      label: t('reportDatasets.col.name'),
      sortable: true,
      sortValue: (row) => localized(row.name),
      render: (row) => localized(row.name),
    },
    {
      key: 'view',
      label: t('reportDatasets.col.view'),
      mono: true,
      sortable: true,
      sortValue: (row) => row.code,
      render: (row) => datasetViewName(row),
    },
    {
      key: 'templates',
      label: t('reportDatasets.col.templates'),
      sortValue: (row) => row.templates.join(', '),
      render: (row) => row.templates.join(', '),
    },
    {
      key: 'consumer',
      label: t('reportDatasets.col.consumer'),
      sortable: true,
      sortValue: (row) => row.consumer ?? '',
      render: (row) => row.consumer ?? '',
    },
    {
      key: 'revision',
      label: t('reportDatasets.col.revision'),
      sortable: true,
      sortValue: (row) => row.publishedRevision ?? 0,
      render: (row) => (row.publishedRevision === null ? '' : String(row.publishedRevision)),
    },
    {
      key: 'state',
      label: t('reportDatasets.col.state'),
      sortable: true,
      sortValue: (row) => datasetState(row),
      render: (row) => {
        const state = datasetState(row);
        return (
          <Badge variant="light" color={StateColor[state]}>
            {stateLabel(state)}
          </Badge>
        );
      },
    },
  ];
}

/**
 * Звітні набори (`/admin/report-datasets`, RDS, PLAN.md 7.1): перелік наборів — стабільних вʼюх `rpt.ds_<Код>` для
 * зовнішніх звітів. Рядок називає вʼюху, шаблони джерел, споживача, діючу редакцію і стан (чи є неопублікована правка).
 *
 * ⚠ Перший зріз екрана: лише перелік і пошук (`?q=`). Створення й редактор — наступними зрізами; набір поки
 * створюють файлом опису через API.
 */
export function ReportDatasetsPage(): JSX.Element {
  const datasets = useReportDatasets();
  const setParams = useUrlParamsSetter();
  const [query] = useUrlState('q');
  // ⛔ `undefined` лишається `undefined`: «ще не приїхало» ≠ «наборів немає».
  const rows = useMemo(
    () => (datasets.data === undefined ? undefined : filterDatasets(datasets.data, query ?? '')),
    [datasets.data, query],
  );
  const tableColumns = useMemo(() => columns(), []);
  const hasAny = (datasets.data?.length ?? 0) > 0;

  return (
    <Stack gap="md" data-list-page="">
      <PageHeader title={t('reportDatasets.title')} description={t('reportDatasets.subtitle')} />

      {hasAny && (
        <Box data-list-filters="">
          <FilterBar
            search={{ label: t('reportDatasets.search.label'), placeholder: t('reportDatasets.search.placeholder') }}
            filters={[]}
            clearLabel={t('filters.clear')}
          />
        </Box>
      )}

      <Box data-list-table="">
        <DataTable<ReportDatasetListItem>
          columns={tableColumns}
          rows={rows}
          rowKey={(item) => String(item.id)}
          isPending={datasets.isPending}
          error={datasets.error}
          onRetry={() => void datasets.refetch()}
          filtered={(query ?? '').trim().length > 0}
          emptyTitle={t('reportDatasets.empty.title')}
          emptyHint={t('reportDatasets.empty.hint')}
          emptyHeadingOrder={2}
          noMatchTitle={t('reportDatasets.noMatches')}
          onClearFilters={() => setParams({ q: null })}
          clearFiltersLabel={t('filters.clear')}
        />
      </Box>
    </Stack>
  );
}
