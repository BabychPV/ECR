import { useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Text } from '@mantine/core';
import { useMutation, useQuery } from '@tanstack/react-query';
import { useSearchParams } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';
import { fetchCalcSubjectExport, listCalcSubjects, previousMonthKey, type CalcSubject } from '@/features/calcSubjects/api';
import { CalcSubjectPanel } from '@/features/calcSubjects/CalcSubjectPanel';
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

/** Значення `?panel=` шторки суб'єкта. */
export function subjectPanelId(id: number): string {
  return `subject-${String(id)}`;
}

/**
 * Факели — розрахунки без документа (✎ integ-flert-ui, DESIGN-pi-composition-methodology §5 L3): суб'єкт × період, стан
 * (відкритий / погоджений), «Перерахувати», «Погодити» і вивантаження «Flaring» у Excel. Відкритий період, чий склад газу
 * змінився, перераховується сам; погоджений не змінюється нічим.
 */
export function FlaringPage(): JSX.Element {
  const [panel, setPanel] = useDetailPanel();
  const [params] = useSearchParams();
  const setParams = useUrlParamsSetter();
  const [exportPeriod, setExportPeriod] = useState<number | null>(() => previousMonthKey());

  const list = useQuery({ queryKey: queryKeys.calcSubjects.list(), queryFn: listCalcSubjects });
  const subjects = list.data?.items;
  const open = subjects?.find((s) => subjectPanelId(s.id) === panel);

  const exportAll = useMutation({
    mutationFn: (periodKey: number) => fetchCalcSubjectExport(periodKey, null),
    onSuccess: (file, periodKey) => saveBlob(file.blob, file.fileName ?? `flaring-${String(periodKey)}.xlsx`),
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
      label: t('flaring.col.subject'),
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
    { key: 'methodology', label: t('flaring.col.methodology'), mono: true, sortValue: (s) => s.methodologyCode, render: (s) => s.methodologyCode },
    { key: 'source', label: t('flaring.col.source'), mono: true, sortValue: (s) => s.dataSourceCode, render: (s) => s.dataSourceCode },
    { key: 'grain', label: t('flaring.col.grain'), mono: true, sortValue: (s) => s.grain, render: (s) => s.grain },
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

  return (
    <ListPage
      header={{ title: t('flaring.title'), description: t('flaring.description') }}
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
          <Group gap="sm" align="flex-end" wrap="nowrap">
            <PeriodPicker value={exportPeriod} onChange={setExportPeriod} label={t('flaring.exportPeriod')} id="flaring-export-period" />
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
          </Group>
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
          emptyTitle={t('flaring.empty')}
          emptyHint={t('flaring.emptyHint')}
          filtered={filtered}
          noMatchTitle={t('flaring.noMatch')}
          onClearFilters={() => setParams({ q: null, state: null })}
          clearFiltersLabel={t('filters.clear')}
          onRetry={() => void list.refetch()}
          onRowClick={(s) => setPanel(subjectPanelId(s.id))}
          selectedKey={open === undefined ? undefined : String(open.id)}
        />
      }
      detail={
        open === undefined
          ? undefined
          : {
              panelId: subjectPanelId(open.id),
              title: open.name,
              subtitle: `${open.code} · ${open.methodologyCode}`,
              closeLabel: t('common.close'),
              size: 'xl',
              children: <CalcSubjectPanel subject={open} canRun={list.data?.canRun === true} canApprove={list.data?.canApprove === true} />,
            }
      }
    />
  );
}
