import { Suspense, useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Skeleton, Stack, Text } from '@mantine/core';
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
import { isEmptyChain, isNotStream } from '@/features/calcSubjects/streamModel';
import { MiniChain } from '@/features/calcSubjects/MiniChain';
import type { DraftApi } from './ExternalCalculationsScreen';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { saveBlob } from '@/shared/download/saveBlob';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import { showApiError } from '@/shared/ui/notify';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter } from '@/shared/ui/useUrlState';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/** The flow screen and the «New flow» editor are separate chunks (route budget `D-132`, 250 KB gzip). */
const StreamScreen = lazyPart(async () => ({ default: (await import('./ExternalCalculationsScreen')).StreamScreen }));
const DiscardModal = lazyPart(async () => ({ default: (await import('./ExternalCalculationsDiscard')).DiscardModal }), DialogNotLoaded);
const StreamEditor = lazyPart(async () => ({ default: (await import('@/features/calcSubjects/StreamEditor')).StreamEditor }));

function EditorFallback(): JSX.Element {
  return <Skeleton h={240} />;
}

/** Value of the flow drawer's `?panel=` (prefix kept from the old «Flares» screen: bookmarks are alive). */
export function subjectPanelId(id: number): string {
  return `subject-${String(id)}`;
}

/** Value of the «New flow» drawer's `?panel=`. */
export const NewStreamPanel = 'new-stream';

/**
 * «External calculations» (✎ integ-calc-pi-4, DESIGN calc-universal-pi §7): list of flows with a mini state chain; the flow
 * drawer — chain, periods with actions (synchronize, calculate, approve), «input | calculated | permit» rows and
 * a no-code editor. Everything comes from the flow configuration; the client has nothing specific to any flow.
 */
export function ExternalCalculationsPage(): JSX.Element {
  // Jobs (synchronization, run) are tracked ABOVE the tabs and the drawer: see `jobTracker.tsx`.
  return (
    <JobTrackerProvider>
      <ExternalCalculations />
    </JobTrackerProvider>
  );
}

function ExternalCalculations(): JSX.Element {
  const [panel, setPanel] = useDetailPanel();
  // ✎ SRC-4: the server requires both rights to write and sync a flow — without them the buttons do not promise an action that would give 403.
  const session = useSession();
  const canWrite = can(session.data, 'Integration.Manage') && can(session.data, 'Calculation.ManageSourceBinding');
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

  // Mini chain in the row: one `…/pipeline` request per flow (flows are few; cache shared with the drawer).
  const chains = useQueries({
    queries: (subjects ?? []).map((s) => ({
      queryKey: streamKeys.pipeline(s.id),
      queryFn: () => getCalcSubjectPipeline(s.id),
    })),
  });
  const chainOf = (id: number) => chains[(subjects ?? []).findIndex((s) => s.id === id)]?.data;
  const chainFailed = (id: number): boolean =>
    isNotStream(chains[(subjects ?? []).findIndex((s) => s.id === id)]?.error) || isEmptyChain(chainOf(id));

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
      // ⚠ The name is the drawer button: a click on the row has no keyboard path, the button does.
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
          secondary={(s.shadowOfCode ?? null) === null ? s.code : `${s.code} · ${t('extcalc.shadowOf', { code: s.shadowOfCode ?? '' })}`}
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
                canSave={canWrite}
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
              <Suspense fallback={<EditorFallback />}>
                <StreamScreen
                  subject={open}
                  panelKey={subjectPanelId(open.id)}
                  canRun={list.data?.canRun === true}
                  canApprove={list.data?.canApprove === true}
                  canReopen={list.data?.canReopen === true}
                  canWrite={canWrite}
                  drafts={drafts}
                />
              </Suspense>
            ),
          };

  // After saving a new flow, focus goes to the heading of its drawer (otherwise it stays on the removed button).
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
                {canWrite && (
                  <Button data-testid="extcalc-new" onClick={() => setPanel(NewStreamPanel)}>
                    {t('extcalc.new')}
                  </Button>
                )}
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
      {pending !== null && (
        <Suspense fallback={null}>
          <DiscardModal
            onKeep={() => setPending(null)}
            onDiscard={() => {
              setDraft(pending.key, null);
              const { action } = pending;
              setPending(null);
              action();
            }}
          />
        </Suspense>
      )}
    </>
  );
}
