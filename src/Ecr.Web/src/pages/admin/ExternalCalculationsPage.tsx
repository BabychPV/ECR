import { useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Stack, Tabs, Text } from '@mantine/core';
import { useMutation, useQueries, useQuery } from '@tanstack/react-query';
import { useSearchParams } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';
import {
  fetchCalcSubjectExport,
  getCalcSubjectPipeline,
  listCalcSubjects,
  previousMonthKey,
  streamKeys,
  type CalcSubject,
} from '@/features/calcSubjects/api';
import { CalcSubjectPanel } from '@/features/calcSubjects/CalcSubjectPanel';
import { StreamEditor } from '@/features/calcSubjects/StreamEditor';
import { isNotStream } from '@/features/calcSubjects/streamModel';
import { MiniChain, StreamPipeline, type StreamTab } from '@/features/calcSubjects/StreamPipeline';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { saveBlob } from '@/features/piData/saveBlob';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import { showApiError } from '@/shared/ui/notify';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter } from '@/shared/ui/useUrlState';

/** Значення `?panel=` шторки потоку (префікс збережено зі старого екрана «Факели»: закладки живі). */
export function subjectPanelId(id: number): string {
  return `subject-${String(id)}`;
}

/** Значення `?panel=` шторки «Новий потік». */
export const NewStreamPanel = 'new-stream';

/** Екран одного потоку: ланцюг стану, періоди з діями і рядками, налаштування. */
function StreamScreen({ subject, canRun, canApprove }: { readonly subject: CalcSubject; readonly canRun: boolean; readonly canApprove: boolean }): JSX.Element {
  const [tab, setTab] = useState<StreamTab>('chain');
  return (
    <Tabs value={tab} onChange={(v) => setTab((v ?? 'chain') as StreamTab)} keepMounted={false} data-testid="extcalc-screen">
      <Tabs.List mb="md">
        <Tabs.Tab value="chain">{t('extcalc.tab.chain')}</Tabs.Tab>
        <Tabs.Tab value="periods">{t('extcalc.tab.periods')}</Tabs.Tab>
        <Tabs.Tab value="settings">{t('extcalc.tab.settings')}</Tabs.Tab>
      </Tabs.List>
      <Tabs.Panel value="chain">
        <StreamPipeline subjectId={subject.id} canRun={canRun} onOpen={setTab} />
      </Tabs.Panel>
      <Tabs.Panel value="periods">
        <CalcSubjectPanel subject={subject} canRun={canRun} canApprove={canApprove} />
      </Tabs.Panel>
      <Tabs.Panel value="settings">
        <StreamEditor streamId={subject.id} onSaved={() => undefined} />
      </Tabs.Panel>
    </Tabs>
  );
}

/**
 * «Зовнішні розрахунки» (✎ integ-calc-pi-4, DESIGN calc-universal-pi §7): перелік потоків із міні-ланцюгом стану; шторка
 * потоку — ланцюг, періоди з діями (синхронізувати, порахувати, погодити), рядки «вхід | розраховане | дозвіл» і
 * редактор без коду. Усе — з конфігурації потоку; у клієнті немає нічого під конкретний потік.
 */
export function ExternalCalculationsPage(): JSX.Element {
  const [panel, setPanel] = useDetailPanel();
  const [params] = useSearchParams();
  const setParams = useUrlParamsSetter();
  const [exportPeriod, setExportPeriod] = useState<number | null>(() => previousMonthKey());

  const list = useQuery({ queryKey: queryKeys.calcSubjects.list(), queryFn: listCalcSubjects });
  const subjects = list.data?.items;
  const open = subjects?.find((s) => subjectPanelId(s.id) === panel);

  // Міні-ланцюг у рядку: по одному запиту `…/pipeline` на потік (потоків одиниці; кеш спільний зі шторкою).
  const chains = useQueries({
    queries: (subjects ?? []).map((s) => ({ queryKey: streamKeys.pipeline(s.id), queryFn: () => getCalcSubjectPipeline(s.id) })),
  });
  const chainFailed = (id: number): boolean => isNotStream(chains[(subjects ?? []).findIndex((s) => s.id === id)]?.error);
  const chainOf = (id: number) => chains[(subjects ?? []).findIndex((s) => s.id === id)]?.data;

  const exportAll = useMutation({
    mutationFn: (periodKey: number) => fetchCalcSubjectExport(periodKey, null),
    onSuccess: (file, periodKey) => saveBlob(file.blob, file.fileName ?? `external-calculations-${String(periodKey)}.xlsx`),
    onError: showApiError,
  });
  const exportLoading = usePendingLoading(exportAll.isPending);

  const query = (params.get('q') ?? '').trim().toLowerCase();
  const state = params.get('state');
  const shown =
    subjects === undefined
      ? undefined
      : subjects.filter(
          (s) =>
            (query.length === 0 ||
              s.code.toLowerCase().includes(query) ||
              s.name.toLowerCase().includes(query) ||
              s.methodologyCode.toLowerCase().includes(query)) &&
            (state === null || (state === 'active') === s.isActive),
        );
  const filtered = query.length > 0 || state !== null;

  const columns: readonly DataTableColumn<CalcSubject>[] = [
    {
      key: 'name',
      label: t('extcalc.col.stream'),
      sortValue: (s) => s.name,
      // ⚠ Назва — кнопка шторки: клац по рядку не має клавіатурного шляху, кнопка — має.
      render: (s) => (
        <TwoLine
          primary={
            <Anchor
              component="button"
              type="button"
              size="sm"
              data-subject-open={s.code}
              onClick={(event) => {
                event.stopPropagation();
                setPanel(subjectPanelId(s.id));
              }}
            >
              {s.name}
            </Anchor>
          }
          secondary={s.code}
        />
      ),
    },
    { key: 'chain', label: t('extcalc.col.chain'), sortable: false, render: (s) => <MiniChain pipeline={chainOf(s.id)} failed={chainFailed(s.id)} /> },
    { key: 'methodology', label: t('flaring.col.methodology'), mono: true, sortValue: (s) => s.methodologyCode, render: (s) => s.methodologyCode },
    { key: 'source', label: t('flaring.col.source'), mono: true, sortValue: (s) => s.dataSourceCode, render: (s) => s.dataSourceCode },
    {
      key: 'active',
      label: t('flaring.col.state'),
      sortValue: (s) => (s.isActive ? 0 : 1),
      render: (s) =>
        s.isActive ? (
          <Text span size="sm">
            {t('flaring.active')}
          </Text>
        ) : (
          <Badge size="sm" variant="light" color="gray">
            {t('flaring.inactive')}
          </Badge>
        ),
    },
  ];

  const detail =
    panel === NewStreamPanel
      ? {
          panelId: NewStreamPanel,
          title: t('extcalc.new.title'),
          subtitle: t('extcalc.new.subtitle'),
          closeLabel: t('common.close'),
          size: 'xl',
          children: (
            <StreamEditor
              streamId={null}
              onCancel={() => setPanel(null)}
              onSaved={(saved) => {
                if (saved.id !== null) setPanel(subjectPanelId(saved.id));
              }}
            />
          ),
        }
      : open === undefined
        ? undefined
        : {
            panelId: subjectPanelId(open.id),
            title: open.name,
            subtitle: `${open.code} · ${open.methodologyCode}`,
            closeLabel: t('common.close'),
            size: 'xl',
            children: <StreamScreen subject={open} canRun={list.data?.canRun === true} canApprove={list.data?.canApprove === true} />,
          };

  return (
    <ListPage
      header={{ title: t('extcalc.title'), description: t('extcalc.description') }}
      filters={
        <Group justify="space-between" align="flex-end" wrap="wrap" gap="md">
          <FilterBar
            search={{ label: t('flaring.search'), placeholder: t('flaring.searchPlaceholder') }}
            filters={[
              {
                id: 'state',
                label: t('flaring.col.state'),
                options: [
                  { value: 'active', label: t('flaring.active') },
                  { value: 'inactive', label: t('flaring.inactive') },
                ],
              },
            ]}
            clearLabel={t('filters.clear')}
          />
          <Stack gap="xs" align="flex-end">
            <Group gap="sm" align="flex-end" wrap="nowrap">
              <PeriodPicker value={exportPeriod} onChange={setExportPeriod} label={t('flaring.exportPeriod')} id="extcalc-export-period" />
              <Button
                variant="default"
                loading={exportLoading}
                disabled={exportPeriod === null}
                data-testid="flaring-export-all"
                onClick={() => {
                  if (exportPeriod !== null && !exportAll.isPending) exportAll.mutate(exportPeriod);
                }}
              >
                {t('flaring.exportAll')}
              </Button>
              <Button data-testid="extcalc-new" onClick={() => setPanel(NewStreamPanel)}>
                {t('extcalc.new')}
              </Button>
            </Group>
          </Stack>
        </Group>
      }
      table={
        <DataTable<CalcSubject>
          columns={columns}
          rows={shown}
          rowKey={(s) => String(s.id)}
          defaultSort={{ key: 'name', direction: 'asc' }}
          urlSortParam="sort"
          isPending={list.isPending}
          error={list.error}
          emptyTitle={t('extcalc.empty')}
          emptyHint={t('extcalc.emptyHint')}
          filtered={filtered}
          noMatchTitle={t('flaring.noMatch')}
          onClearFilters={() => setParams({ q: null, state: null })}
          clearFiltersLabel={t('filters.clear')}
          onRetry={() => void list.refetch()}
          onRowClick={(s) => setPanel(subjectPanelId(s.id))}
          selectedKey={open === undefined ? undefined : String(open.id)}
        />
      }
      detail={detail}
    />
  );
}
