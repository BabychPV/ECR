import { Suspense, useState, type JSX } from 'react';
import { Anchor, Badge, Button, Group, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';
import {
  deleteStream,
  getStream,
  listComponents,
  listStreams,
  monthOf,
  streamNumber,
  startImport,
  type GasChangeResult,
  type GasImportRun,
  type GasStreamDetail,
  type GasStreamListItem,
} from '@/features/gasComposition/api';
import { isChangedMeanwhile, useRereadIfGone, useRereadStream } from '@/features/gasComposition/changedMeanwhile';
import { rounded, sumNotCheckedText } from '@/features/gasComposition/sumText';
import { StreamFormModal } from '@/features/gasComposition/StreamFormModal';
import { formatDateTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import { showApiError, showDone, showWarning } from '@/shared/ui/notify';
import type { StatItem } from '@/shared/ui/StatStrip';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { lazyPart } from '@/shared/ui/lazyPart';

/** Flow drawer — a lazy chunk: closed by default, the list route does not pay for it. */
const StreamDetailBody = lazyPart(() => import('@/features/gasComposition/StreamDetailBody'));

/** Value of the flow drawer's `?panel=`. */
export function streamPanelId(id: number): string {
  return `stream-${String(id)}`;
}

/** Strip indicator that filters: flows with a version whose Σ is further from 100 % than the rule allows, or without composition. */
const DeviatingStat = 'deviating';

/** Strip indicator that filters: flows with a version where 0 < Σ < 90 % (most likely an incomplete composition). */
const LowSumStat = 'lowSum';

/** Strip indicator that filters: flows with a version without composition («No composition»). */
const NoCompositionStat = 'noComposition';

/** State of the import run — keys as literals (the catalog guard sees each). */
function importStatusText(status: string): string {
  switch (status) {
    case 'Running':
      return t('gasComposition.import.status.running');
    case 'Succeeded':
      return t('gasComposition.import.status.succeeded');
    case 'Degraded':
      return t('gasComposition.import.status.degraded');
    default:
      return t('gasComposition.import.status.failed');
  }
}

/** Why the import was not applied; unknown reason — no explanation (the status already said the main thing). */
function importReasonText(reason: string, settingKey: string | null | undefined): string {
  switch (reason) {
    case 'emptyResult':
      return t('gasComposition.import.reason.emptyResult');
    case 'deactivationLimit':
      return t('gasComposition.import.reason.deactivationLimit');
    case 'mappingErrors':
      return t('gasComposition.import.reason.mappingErrors');
    case 'truncated':
      return t('gasComposition.import.reason.truncated');
    case 'registryIncompatible':
      return t('gasComposition.import.reason.registryIncompatible');
    case 'writerRejected':
      return t('gasComposition.import.reason.writerRejected');
    case 'alreadyImported':
      return t('gasComposition.import.reason.alreadyImported');
    case 'notConfigured':
      return t('gasComposition.import.reason.notConfigured', { key: settingKey ?? '' });
    default:
      return '';
  }
}

/** State of the import run as text in the interface language. */
function importRunText(run: GasImportRun): string {
  const head = t('gasComposition.import.lastRun', { time: formatDateTime(run.startedAt), status: importStatusText(run.status) });
  if (run.reason !== null && run.reason !== undefined) return `${head} ${importReasonText(run.reason, run.message)}`.trim();
  return `${head} ${t('gasComposition.import.counts', { rows: run.sourceRows, added: run.added })}`;
}

/** The done text plus what the change recalculates; the documents are held until then, so a deletion says it too. */
function withRecalculation(done: string, result: GasChangeResult): string {
  return result.queuedYears.length > 0 ? `${done} ${t('gasComposition.recalcQueued', { years: result.queuedYears.join(', ') })}` : done;
}

/**
 * Gas composition (D-610, human 24.11): flows with cases and composition versions, owner — ECR. The list — filters and Σ check;
 * flow drawer — version scale of each case and an editor. While ECR has no flow at all, at the top — a one-time import from
 * FLERT (FLERT is only read).
 */
export function GasCompositionPage(): JSX.Element {
  const queryClient = useQueryClient();
  const [panel, setPanel] = useDetailPanel();
  const [params] = useSearchParams();
  const [stat, setStat] = useUrlState('stat');
  const setParams = useUrlParamsSetter();
  // When «Import from FLERT» was pressed (ms); `null` — not waiting for an import.
  const [importingSince, setImportingSince] = useState<number | null>(null);

  const list = useQuery({
    queryKey: queryKeys.gasComposition.streams(),
    queryFn: listStreams,
    // After «Import from FLERT» — until the job finishes writing the log, the list is re-read (the import takes seconds).
    refetchInterval: (query) => {
      if (importingSince === null) return false;
      const run = query.state.data?.import.lastRun;
      const finished = run?.finishedAt !== null && run?.finishedAt !== undefined && Date.parse(run.startedAt) >= importingSince - 60_000;
      return finished ? false : 3000;
    },
  });
  const components = useQuery({ queryKey: queryKeys.gasComposition.components(), queryFn: listComponents, staleTime: 60 * 60 * 1000 });

  const streams = list.data?.streams;
  const [form, setForm] = useState<GasStreamDetail | 'new' | null>(null);
  const [typingIn, setTypingIn] = useState<number | undefined>();
  // F418: a stream someone else deleted leaves the list, but the drawer stays while a form with typed values is open in it.
  const typed = form !== null && form !== 'new' ? form.id : typingIn;
  const openId =
    streams?.find((s) => streamPanelId(s.id) === panel)?.id ?? (typed !== undefined && streamPanelId(typed) === panel ? typed : undefined);
  const detail = useQuery({
    queryKey: queryKeys.gasComposition.stream(openId),
    queryFn: () => getStream(openId ?? 0),
    enabled: openId !== undefined,
  });

  const [deleting, setDeleting] = useState<GasStreamDetail | null>(null);

  const applied = async (result: GasChangeResult): Promise<void> => {
    if (result.stream !== null && result.stream !== undefined) {
      queryClient.setQueryData(queryKeys.gasComposition.stream(result.stream.id), result.stream);
    }
    await queryClient.invalidateQueries({ queryKey: queryKeys.gasComposition.streams() });
    showDone(withRecalculation(t('gasComposition.saved'), result));
    if (result.failedYears.length > 0) {
      showWarning(t('gasComposition.recalcFailed', { years: result.failedYears.join(', ') }));
    }
  };

  const reread = useRereadStream();
  const rereadIfGone = useRereadIfGone();
  const remove = useMutation({
    mutationFn: (stream: GasStreamDetail) => deleteStream(stream.id, stream.contentVersion),
    onSuccess: async (result) => {
      // LOW: «Deleted.» without a subject — we name what exactly was deleted.
      const deletedName = deleting?.name ?? '';
      setDeleting(null);
      setPanel(null);
      await queryClient.invalidateQueries({ queryKey: queryKeys.gasComposition.streams() });
      showDone(withRecalculation(deletedName.length > 0 ? t('gasComposition.deletedNamed', { name: deletedName }) : t('gasComposition.deleted'), result));
      if (result.failedYears.length > 0) showWarning(t('gasComposition.recalcFailed', { years: result.failedYears.join(', ') }));
    },
    onError: async (error, stream) => {
      showApiError(error);
      const gone = rereadIfGone(error);
      if (!gone && !isChangedMeanwhile(error)) return;
      // Deleting is asked again from the values stored now.
      setDeleting(null);
      if (gone) return;
      await reread(stream.id);
    },
  });

  const runImport = useMutation({
    mutationFn: startImport,
    onSuccess: () => {
      setImportingSince(Date.now());
      showDone(t('gasComposition.import.queued'));
    },
    onError: showApiError,
  });

  const query = (params.get('q') ?? '').trim().toLowerCase();
  const location = params.get('location');
  const sour = params.get('sour');
  const shown =
    streams === undefined
      ? undefined
      : streams.filter(
          (s) =>
            (query.length === 0 ||
              s.name.toLowerCase().includes(query) ||
              (streamNumber(s.number) ?? '').toLowerCase().includes(query) ||
              String(s.streamId) === query) &&
            (location === null || (location === 'onshore') === s.isOnshore) &&
            (sour === null || (sour === 'yes') === s.isSour) &&
            (stat !== DeviatingStat || s.deviatingVersions > 0) &&
            (stat !== LowSumStat || s.lowSumVersions > 0) &&
            (stat !== NoCompositionStat || s.noCompositionVersions > 0),
        );
  const filtered = query.length > 0 || location !== null || sour !== null || stat !== null;

  const all = streams ?? [];
  const sumCheck = list.data?.sumCheck ?? null;
  // No registries yet: there is no limit to name, and nothing to count.
  const lowSum = sumCheck === null ? '—' : rounded(Number(sumCheck.lowSumBelow));
  const stats: readonly [StatItem, StatItem, StatItem, StatItem] = [
    { id: 'streams', label: t('gasComposition.statStreams'), value: all.length, filter: false },
    { id: DeviatingStat, label: t('gasComposition.statDeviating'), value: all.filter((s) => s.deviatingVersions > 0).length },
    { id: LowSumStat, label: t('gasComposition.statLowSum', { limit: lowSum }), value: all.filter((s) => s.lowSumVersions > 0).length },
    { id: NoCompositionStat, label: t('gasComposition.statNoComposition'), value: all.filter((s) => s.noCompositionVersions > 0).length },
  ];

  const sumCompared = sumCheck !== null && sumCheck.tolerance !== null;

  const columns: readonly DataTableColumn<GasStreamListItem>[] = [
    // ⛔ LUX AC-18: the technical Id (FLERT Stream_ID) is not a list column: it stays in search and the drawer subtitle.
    { key: 'number', label: t('gasComposition.col.number'), sortValue: (s) => streamNumber(s.number) ?? '', render: (s) => streamNumber(s.number) ?? '—' },
    {
      key: 'name',
      label: t('gasComposition.col.name'),
      sortValue: (s) => s.name,
      // ⚠ The name is the drawer button: a click on the row has no keyboard path, the button does.
      render: (s) => (
        <TwoLine
          primary={
            <Anchor
              component="button"
              type="button"
              size="sm"
              data-stream-open={s.streamId}
              onClick={(event) => {
                event.stopPropagation();
                setPanel(streamPanelId(s.id));
              }}
            >
              {s.name}
            </Anchor>
          }
          secondary={
            [s.isOnshore ? t('gasComposition.onshore') : t('gasComposition.offshore'), s.isSour ? t('gasComposition.sour') : null, s.hidden ? t('gasComposition.hiddenBadge') : null]
              .filter((x) => x !== null)
              .join(' · ')
          }
        />
      ),
    },
    { key: 'caseCount', label: t('gasComposition.col.cases'), num: true, render: (s) => String(s.caseCount) },
    { key: 'versionCount', label: t('gasComposition.col.versions'), num: true, render: (s) => String(s.versionCount) },
    { key: 'latestFrom', label: t('gasComposition.col.latest'), sortValue: (s) => s.latestFrom ?? '', render: (s) => (s.latestFrom === null || s.latestFrom === undefined ? '—' : monthOf(s.latestFrom)) },
    {
      key: 'deviatingVersions',
      label: t('gasComposition.col.sum'),
      sortValue: (s) => s.deviatingVersions,
      // Marks the person looks for: «no composition» and a Σ below the limit — separate from the general «not 100 %».
      render: (s) =>
        s.deviatingVersions === 0 ? (
          <Text span size="sm" c="dimmed">
            {sumCompared ? t('gasComposition.sumOk') : '—'}
          </Text>
        ) : (
          <Group gap="xs" wrap="wrap">
            {s.noCompositionVersions > 0 && (
              <Badge size="sm" variant="light" color="statusError">
                {t('gasComposition.badgeNoComposition', { count: s.noCompositionVersions })}
              </Badge>
            )}
            {s.lowSumVersions > 0 && (
              <Badge size="sm" variant="light" color="statusWarning">
                {t('gasComposition.badgeLowSum', { limit: lowSum, count: s.lowSumVersions })}
              </Badge>
            )}
            {s.deviatingVersions - s.noCompositionVersions - s.lowSumVersions > 0 && (
              <Badge size="sm" variant="light" color="statusWarning">
                {t('gasComposition.sumDeviating', { count: s.deviatingVersions - s.noCompositionVersions - s.lowSumVersions })}
              </Badge>
            )}
          </Group>
        ),
    },
  ];

  const canEdit = list.data?.canEdit === true;
  const open = detail.data;
  const lastRun = list.data?.import.lastRun ?? null;

  /*
   * ⛔ Flow dialogs (edit, delete) must be in the DOM AFTER the drawer: Mantine places portals in order, and a dialog
   * mounted before the drawer was drawn under it — the «Remove» button was visible but not clickable (found by e2e).
   */
  const streamModals = (
    <>
        <StreamFormModal
          target={form}
          onClose={() => setForm(null)}
          onSaved={(result) => {
            setForm(null);
            void applied(result);
            if (result.stream !== null && result.stream !== undefined) setPanel(streamPanelId(result.stream.id));
          }}
        />
  
        <ConfirmModal
          opened={deleting !== null}
          title={t('gasComposition.deleteStreamTitle', { name: deleting?.name ?? '' })}
          verb={t('common.delete')}
          isPending={remove.isPending}
          onConfirm={() => {
            if (deleting !== null) remove.mutate(deleting);
          }}
          onClose={() => setDeleting(null)}
        >
          <Text size="sm">{t('gasComposition.deleteStreamText')}</Text>
        </ConfirmModal>
    </>
  );

  return (
    <ListPage
      header={{
        title: t('gasComposition.title'),
        description: t('gasComposition.description'),
        primary: canEdit ? { label: t('gasComposition.newStream'), onClick: () => setForm('new') } : undefined,
      }}
      stats={streams === undefined ? undefined : { label: t('gasComposition.statsLabel'), items: stats, active: stat, onSelect: setStat }}
      filters={
        <>
          {list.data?.import.available === true && (
            <Banner
              tone="info"
              testId="gas-import"
              title={t('gasComposition.import.title')}
              text={
                <>
                  <Text size="sm">{t('gasComposition.import.text')}</Text>
                  {lastRun !== null && (
                    <Text size="sm" c="dimmed" mt="xs" data-testid="gas-import-last-run">
                      {importRunText(lastRun)}
                    </Text>
                  )}
                  {!list.data.canImport && (
                    <Text size="sm" c="dimmed" mt="xs">
                      {t('gasComposition.import.noRight')}
                    </Text>
                  )}
                </>
              }
              actions={
                list.data.canImport
                  ? [{ label: t('gasComposition.import.button'), onClick: () => { if (!runImport.isPending) runImport.mutate(); } }]
                  : undefined
              }
            />
          )}
          {sumCheck !== null && !sumCompared && (streams?.length ?? 0) > 0 && (
            <Banner tone="warning" testId="gas-sum-not-checked" text={sumNotCheckedText(sumCheck)} />
          )}
          <FilterBar
            search={{ label: t('gasComposition.search'), placeholder: t('gasComposition.searchPlaceholder') }}
            filters={[
              {
                id: 'location',
                label: t('gasComposition.location'),
                options: [
                  { value: 'onshore', label: t('gasComposition.onshore') },
                  { value: 'offshore', label: t('gasComposition.offshore') },
                ],
              },
              {
                // ⛔ LUX AC-18: «Sour» is a gas type, not a location; a separate filter labeled «Gas type».
                id: 'sour',
                label: t('gasComposition.gasType'),
                options: [
                  { value: 'yes', label: t('gasComposition.sour') },
                  { value: 'no', label: t('gasComposition.sweet') },
                ],
              },
            ]}
            clearLabel={t('filters.clear')}
          />
        </>
      }
      table={
        <DataTable<GasStreamListItem>
          columns={columns}
          rows={shown}
          rowKey={(s) => String(s.id)}
          defaultSort={{ key: 'name', direction: 'asc' }}
          urlSortParam="sort"
          isPending={list.isPending}
          error={list.error}
          emptyTitle={t('gasComposition.empty')}
          emptyHint={t('gasComposition.emptyHint')}
          filtered={filtered}
          noMatchTitle={t('gasComposition.noMatch')}
          onClearFilters={() => setParams({ q: null, location: null, sour: null, stat: null })}
          clearFiltersLabel={t('filters.clear')}
          onRetry={() => void list.refetch()}
          onRowClick={(s) => setPanel(streamPanelId(s.id))}
          selectedKey={openId === undefined ? undefined : String(openId)}
        />
      }
      detail={
        open === undefined || openId === undefined
          ? undefined
          : {
              panelId: streamPanelId(open.id),
              title: open.name,
              subtitle: `${t('gasComposition.detail.streamId')} ${String(open.streamId)}`,
              closeLabel: t('common.close'),
              size: 'xl',
              footer: open.canEdit ? (
                <>
                  <Button
                    variant="outline"
                    color="statusError"
                    mr="auto"
                    onClick={() => {
                      remove.reset();
                      setDeleting(open);
                    }}
                  >
                    {t('gasComposition.deleteStream')}
                  </Button>
                  <Button onClick={() => setForm(open)}>{t('gasComposition.editStream')}</Button>
                </>
              ) : undefined,
              children: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <StreamDetailBody stream={open} components={components.data ?? []} sumCheck={sumCheck} onChanged={(result) => void applied(result)} onTyping={setTypingIn} />
                  {streamModals}
                </Suspense>
              ),
            }
      }
    >
      {/* Without an open drawer — here; with it — inside the drawer (otherwise the dialog would end up UNDER it). */}
      {open === undefined || openId === undefined ? streamModals : null}
    </ListPage>
  );
}
