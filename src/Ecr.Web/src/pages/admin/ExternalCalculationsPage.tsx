import { lazy, Suspense, useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Modal, Skeleton, Stack, Tabs, Text } from '@mantine/core';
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
  type CalcSubjectStream,
} from '@/features/calcSubjects/api';
import { JobTrackerProvider } from '@/features/calcSubjects/jobTracker';
import { isNotStream } from '@/features/calcSubjects/streamModel';
import { MiniChain, StreamPipeline, type StreamTab } from '@/features/calcSubjects/StreamPipeline';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { saveBlob } from '@/features/piData/saveBlob';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { DiscardPrompt } from '@/shared/ui/DiscardPrompt';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import { showApiError } from '@/shared/ui/notify';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter } from '@/shared/ui/useUrlState';

/**
 * Редактор потоку — окремий чанк: він найважчий у розділі й потрібен лише на вкладці «Налаштування» та в «Новому потоці»
 * (бюджет маршруту `D-132`, 250 КБ gzip: динамічні чанки у вагу маршруту не входять).
 */
const StreamEditor = lazy(async () => ({ default: (await import('@/features/calcSubjects/StreamEditor')).StreamEditor }));

const CalcSubjectPanel = lazy(async () => ({ default: (await import('@/features/calcSubjects/CalcSubjectPanel')).CalcSubjectPanel }));

function EditorFallback(): JSX.Element {
  return <Skeleton h={240} />;
}

/** Значення `?panel=` шторки потоку (префікс збережено зі старого екрана «Факели»: закладки живі). */
export function subjectPanelId(id: number): string {
  return `subject-${String(id)}`;
}

/** Значення `?panel=` шторки «Новий потік». */
export const NewStreamPanel = 'new-stream';

/** Чернетки редактора за ключем шторки; живуть над шторкою, тож закриття шторки їх не губить. */
interface DraftApi {
  readonly drafts: Readonly<Record<string, CalcSubjectStream>>;
  readonly setDraft: (key: string, draft: CalcSubjectStream | null) => void;
  /** Виконує дію; якщо чернетка `key` незбережена — спершу питає «Відкинути зміни?». */
  readonly guard: (key: string, action: () => void) => void;
}

/** Екран одного потоку: ланцюг стану, періоди з діями і рядками, налаштування. */
function StreamScreen({
  subject,
  canRun,
  canApprove,
  drafts,
}: {
  readonly subject: CalcSubject;
  readonly canRun: boolean;
  readonly canApprove: boolean;
  readonly drafts: DraftApi;
}): JSX.Element {
  const [tab, setTab] = useState<StreamTab>('chain');
  const key = subjectPanelId(subject.id);
  const onDraftChange = useCallback((d: CalcSubjectStream | null) => drafts.setDraft(key, d), [drafts, key]);
  // ⛔ Із вкладки «Налаштування» з незбереженими змінами виходять лише після підтвердження.
  const go = (next: StreamTab): void => (tab === 'settings' && next !== 'settings' ? drafts.guard(key, () => setTab(next)) : setTab(next));
  return (
    <Tabs value={tab} onChange={(v) => go((v ?? 'chain') as StreamTab)} keepMounted={false} data-testid="extcalc-screen">
      <Tabs.List mb="md">
        <Tabs.Tab value="chain">{t('extcalc.tab.chain')}</Tabs.Tab>
        <Tabs.Tab value="periods">{t('extcalc.tab.periods')}</Tabs.Tab>
        <Tabs.Tab value="settings">{t('extcalc.tab.settings')}</Tabs.Tab>
      </Tabs.List>
      <Tabs.Panel value="chain">
        <StreamPipeline subjectId={subject.id} canRun={canRun} onOpen={go} />
      </Tabs.Panel>
      <Tabs.Panel value="periods">
        <Suspense fallback={<EditorFallback />}>
          <CalcSubjectPanel subject={subject} canRun={canRun} canApprove={canApprove} />
        </Suspense>
      </Tabs.Panel>
      <Tabs.Panel value="settings">
        <Suspense fallback={<EditorFallback />}>
          <StreamEditor streamId={subject.id} onSaved={() => undefined} draft={drafts.drafts[key]} onDraftChange={onDraftChange} />
        </Suspense>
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
  // Задачі (синхронізація, прогін) відстежуються НАД вкладками й шторкою: див. `jobTracker.tsx`.
  return (
    <JobTrackerProvider>
      <ExternalCalculations />
    </JobTrackerProvider>
  );
}

function ExternalCalculations(): JSX.Element {
  const [panel, setPanel] = useDetailPanel();
  const [draftMap, setDraftMap] = useState<Readonly<Record<string, CalcSubjectStream>>>({});
  const [pending, setPending] = useState<{
    readonly key: string;
    readonly action: () => void;
  } | null>(null);
  const created = useRef<number | null>(null);
  const setDraft = useCallback(
    (key: string, draft: CalcSubjectStream | null) =>
      setDraftMap((current) => {
        if (draft === null) {
          if (!(key in current)) return current;
          return Object.fromEntries(Object.entries(current).filter(([k]) => k !== key));
        }
        return current[key] === draft ? current : { ...current, [key]: draft };
      }),
    [],
  );
  const guard = useCallback(
    (key: string, action: () => void) => (draftMap[key] === undefined ? action() : setPending({ key, action })),
    [draftMap],
  );
  const drafts: DraftApi = { drafts: draftMap, setDraft, guard };

  const [params] = useSearchParams();
  const setParams = useUrlParamsSetter();
  const [exportPeriod, setExportPeriod] = useState<number | null>(() => previousMonthKey());

  const list = useQuery({
    queryKey: queryKeys.calcSubjects.list(),
    queryFn: listCalcSubjects,
  });
  const subjects = list.data?.items;
  const open = subjects?.find((s) => subjectPanelId(s.id) === panel);

  // Міні-ланцюг у рядку: по одному запиту `…/pipeline` на потік (потоків одиниці; кеш спільний зі шторкою).
  const chains = useQueries({
    queries: (subjects ?? []).map((s) => ({
      queryKey: streamKeys.pipeline(s.id),
      queryFn: () => getCalcSubjectPipeline(s.id),
    })),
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
    {
      key: 'chain',
      label: t('extcalc.col.chain'),
      sortable: false,
      render: (s) => <MiniChain pipeline={chainOf(s.id)} failed={chainFailed(s.id)} />,
    },
    {
      key: 'methodology',
      label: t('flaring.col.methodology'),
      mono: true,
      sortValue: (s) => s.methodologyCode,
      render: (s) => s.methodologyCode,
    },
    {
      key: 'source',
      label: t('flaring.col.source'),
      mono: true,
      sortValue: (s) => s.dataSourceCode,
      render: (s) => s.dataSourceCode,
    },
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
            <Suspense fallback={<EditorFallback />}>
              <StreamEditor
                streamId={null}
                draft={draftMap[NewStreamPanel]}
                onDraftChange={(d) => setDraft(NewStreamPanel, d)}
                onCancel={() => guard(NewStreamPanel, () => setPanel(null))}
                onSaved={(saved) => {
                  if (saved.id !== null) {
                    created.current = saved.id;
                    setPanel(subjectPanelId(saved.id));
                  }
                }}
              />
            </Suspense>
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
            children: (
              <StreamScreen
                subject={open}
                canRun={list.data?.canRun === true}
                canApprove={list.data?.canApprove === true}
                drafts={drafts}
              />
            ),
          };

  // Після збереження нового потоку фокус — на заголовок його шторки (інакше він лишається на знятій кнопці).
  const openId = open?.id;
  useEffect(() => {
    if (openId === undefined || created.current !== openId) return;
    created.current = null;
    const frame = requestAnimationFrame(() => {
      const heading = document.querySelector<HTMLElement>(`[data-panel="${subjectPanelId(openId)}"] h2`);
      heading?.setAttribute('tabindex', '-1');
      heading?.focus();
    });
    return () => cancelAnimationFrame(frame);
  }, [openId]);

  return (
    <>
      <ListPage
        header={{
          title: t('extcalc.title'),
          description: t('extcalc.description'),
        }}
        filters={
          <Group justify="space-between" align="flex-end" wrap="wrap" gap="md">
            <FilterBar
              search={{
                label: t('flaring.search'),
                placeholder: t('flaring.searchPlaceholder'),
              }}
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
                <PeriodPicker
                  value={exportPeriod}
                  onChange={setExportPeriod}
                  label={t('flaring.exportPeriod')}
                  id="extcalc-export-period"
                />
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
      <Modal opened={pending !== null} onClose={() => setPending(null)} withCloseButton={false} size="sm" centered title={null}>
        <DiscardPrompt
          onKeep={() => setPending(null)}
          onDiscard={() => {
            if (pending === null) return;
            setDraft(pending.key, null);
            const { action } = pending;
            setPending(null);
            action();
          }}
        />
      </Modal>
    </>
  );
}
