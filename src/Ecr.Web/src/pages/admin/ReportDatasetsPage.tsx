import { Suspense, useEffect, useMemo, useState, type JSX } from 'react';
import { Anchor, Badge, Box, Button, Checkbox, Group, Stack } from '@mantine/core';
import { Link, useNavigate } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { DataTable } from '@/shared/ui/DataTable';
import type { DataTableColumn } from '@/shared/ui/DataTable/types';
import { FilterBar } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { can, useSession } from '@/shared/session/useSession';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { useReportDatasets, type ReportDatasetListItem } from '@/features/reportDatasets/api';
import { ListRebuildNotice } from '@/features/reportDatasets/ViewsRebuildNotice';
import { DatasetLifecycleDialog } from '@/features/reportDatasets/DatasetLifecycleDialog';
import { stateBadgeProps } from '@/features/reportDatasets/neutralBadge';
import { datasetEditorPath } from '@/features/reportDatasets/datasetPaths';
import {
  datasetState,
  datasetTitle,
  datasetViewName,
  filterDatasets,
  lifecycleAction,
  type DatasetListState,
} from '@/features/reportDatasets/listModel';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// The create dialog opens rarely, yet pulls in a form, table picker and LocalizedInput - not into the route chunk (budget D-132).
const CreateDatasetModal = lazyPart(async () => ({
  default: (await import('@/features/reportDatasets/CreateDatasetModal')).CreateDatasetModal,
}), DialogNotLoaded);

/** State color; `null` — neutral badge (Mantine's gray `light` does not pass AA contrast). */
const StateColor: Record<DatasetListState, string | null> = {
  published: 'statusSuccess',
  publishedWithDraft: 'statusWarning',
  draftOnly: null,
  inactive: null,
};

/** State label. ⛔ Keys as literals: the string-catalog guard sees only literals. */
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

function columns(
  onAction: ((item: ReportDatasetListItem, mode: 'delete' | 'archive') => void) | null,
): DataTableColumn<ReportDatasetListItem>[] {
  return [
    {
      key: 'name',
      label: t('reportDatasets.col.name'),
      sortable: true,
      sortValue: (row) => datasetTitle(row.name, row.code),
      render: (row) => (
        <Anchor component={Link} to={datasetEditorPath(row.id)}>
          {datasetTitle(row.name, row.code)}
        </Anchor>
      ),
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
        return <Badge {...stateBadgeProps(StateColor[state])}>{stateLabel(state)}</Badge>;
      },
    },
    ...(onAction === null
      ? []
      : [
          {
            key: 'actions',
            label: t('reportDatasets.col.actions'),
            render: (row: ReportDatasetListItem) => {
              const mode = lifecycleAction(row);
              return mode === null ? null : (
                <Button
                  size="xs"
                  variant="default"
                  aria-label={
                    mode === 'delete'
                      ? t('reportDatasets.lifecycle.deleteAria', { code: row.code })
                      : t('reportDatasets.lifecycle.archiveAria', { code: row.code })
                  }
                  onClick={() => onAction(row, mode)}
                >
                  {mode === 'delete' ? t('reportDatasets.lifecycle.deleteAction') : t('reportDatasets.lifecycle.archiveAction')}
                </Button>
              );
            },
          } satisfies DataTableColumn<ReportDatasetListItem>,
        ]),
  ];
}

/**
 * Report datasets (`/admin/report-datasets`, RDS, PLAN.md 7.1): list of datasets — stable views `rpt.ds_<Code>` for
 * external reports. A row names the view, the source templates, the consumer, the current revision and the state (whether there is an unpublished edit).
 *
 * The row name leads to the editor (`/admin/report-datasets/:id`); "Create" (right `ReportDataset.Edit`) — a dialog with
 * three entry points: from a template table, empty, description file. Search — `?q=`.
 */
export function ReportDatasetsPage(): JSX.Element {
  const datasets = useReportDatasets();
  const setParams = useUrlParamsSetter();
  const [query] = useUrlState('q');
  // ⛔ `undefined` stays `undefined`: "not arrived yet" ≠ "no datasets".
  const [archived, setArchived] = useUrlState('archived');
  const showArchived = archived === '1';
  const rows = useMemo(
    () => (datasets.data === undefined ? undefined : filterDatasets(datasets.data, query ?? '', showArchived)),
    [datasets.data, query, showArchived],
  );
  const session = useSession();
  const mayEdit = can(session.data, 'ReportDataset.Edit') && session.data?.isSimulation !== true;
  const [acting, setActing] = useState<{ item: ReportDatasetListItem; mode: 'delete' | 'archive' } | null>(null);
  const tableColumns = useMemo(() => columns(mayEdit ? (item, mode) => setActing({ item, mode }) : null), [mayEdit]);
  const hasAny = (datasets.data?.length ?? 0) > 0;
  // ✎ integ-calc-pi-4: `?calcSubject=<code>` opens "Create" with the calculation stream as the source (only with the edit right).
  const [calcSubject] = useUrlState('calcSubject');
  const [creating, setCreating] = useState(false);
  useEffect(() => {
    if (mayEdit && calcSubject !== null && calcSubject !== '') setCreating(true);
  }, [mayEdit, calcSubject]);
  const navigate = useNavigate();

  return (
    <Stack gap="md" data-list-page="">
      <PageHeader
        title={t('reportDatasets.title')}
        description={t('reportDatasets.subtitle')}
        actions={mayEdit ? <Button onClick={() => setCreating(true)}>{t('reportDatasets.create.open')}</Button> : undefined}
      />

      {creating && (
        <Suspense fallback={null}>
          <CreateDatasetModal
            opened
            initialCalcSubject={calcSubject}
            onClose={() => {
              setCreating(false);
              if (calcSubject !== null) setParams({ calcSubject: null });
            }}
            onCreated={(id) => {
              // The parameter is removed (replace) BEFORE navigating: "Back" from the editor does not open the dialog again.
              if (calcSubject !== null) setParams({ calcSubject: null });
              void navigate(datasetEditorPath(id));
            }}
          />
        </Suspense>
      )}

      {acting !== null && <DatasetLifecycleDialog dataset={acting.item} mode={acting.mode} onClose={() => setActing(null)} />}

      {datasets.data !== undefined && <ListRebuildNotice items={datasets.data} />}

      {hasAny && (
        <Box data-list-filters="">
          <FilterBar
            search={{ label: t('reportDatasets.search.label'), placeholder: t('reportDatasets.search.placeholder') }}
            filters={[]}
            clearLabel={t('filters.clear')}
          />
          <Group mt="xs">
            <Checkbox
              label={t('reportDatasets.lifecycle.showArchived')}
              checked={showArchived}
              onChange={(event) => setArchived(event.currentTarget.checked ? '1' : null)}
            />
          </Group>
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
