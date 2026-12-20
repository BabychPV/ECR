import { useState, type JSX } from 'react';
import {
  Alert,
  Anchor,
  Badge,
  Button,
  Group,
  Loader,
  Modal,
  Paper,
  SimpleGrid,
  Stack,
  Text,
  Textarea,
  TextInput,
} from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { formatDateTime, formatNumber } from '@/shared/format';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { SourceEntitiesQueryKey } from './sourceEntityApi';
import {
  deleteImpactKey,
  deleteSourceObject,
  fetchDeleteImpact,
  SourceDeletionsQueryKey,
  type SourceDeleteImpact,
  type SourceDeleteImpactGroup,
  type SourceDeleteImpactItem,
  type SourceDeletionKind,
} from './sourceDeletionApi';

/** How many group items to show before "N more". */
const VisibleItems = 50;

/**
 * Counter tiles — erasure plan tables that a person recognizes; the rest is summed into "other rows". The order is as in the layout.
 * ⚠ The table names here are only labels: what exactly is erased is decided by the server by the model (DESIGN §4).
 */
const CountTiles = [
  ['calc.CalcSubjectSourceRow', 'sourceRows'],
  ['calc.CalculationResult', 'results'],
  ['calc.CalculationRun', 'runs'],
  ['calc.CalcSubjectPeriod', 'months'],
  ['itg.CollectionRun', 'collectionRuns'],
  ['ext.RawDataPoint', 'points'],
] as const;

/** Group order — as in the layout; `entities` — only for a connection. */
const GroupOrder = ['entities', 'streams', 'documents', 'projects', 'methodologies', 'configuration'] as const;

const StatusColor: Readonly<Record<string, string>> = {
  Approved: 'statusWarning',
  Archived: 'statusError',
  STREAMVALUE: 'statusError',
  Draft: 'statusSuccess',
  Submitted: 'statusInfo',
  Active: 'statusSuccess',
};

/**
 * ✎ integ-source-delete-cascade (human 17.12: "everyone who used them must be gathered into a list and shown to the user
 * before deletion"; quiz — "Trash 30 days + block", confirmation by name): an impact dialog per the layout
 * `design/source-delete-1217/mockup.html`.
 *
 * ⛔ The delete button is active only when: there is no block and nothing in progress; the reason is not empty; the typed name matches EXACTLY (with
 * case). The server checks the same once more — both the version (`If-Match`) and the consequences hash: the list changed —
 * `409 deleteImpactChanged`, the dialog re-reads the consequences and shows the new list.
 */
export function SourceDeleteDialog({
  kind,
  id,
  name,
  opened,
  onClose,
  onDeleted,
  onDeactivate,
}: {
  readonly kind: SourceDeletionKind;
  readonly id: number;
  /**
   * The name from the row the dialog was opened from: the heading is at once "Delete connection “X”", not empty quotes while the
   * consequences load (tester b85, MED). After the response — the server's name (that is what must be typed to confirm).
   */
  readonly name?: string;
  readonly opened: boolean;
  readonly onClose: () => void;
  /** After 202: e.g. return to the connection list. */
  readonly onDeleted?: () => void;
  /** "Only stop collection?" — a reversible action instead of deleting. */
  readonly onDeactivate?: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [typed, setTyped] = useState('');

  const impact = useQuery({
    queryKey: deleteImpactKey(kind, id),
    queryFn: () => fetchDeleteImpact(kind, id),
    enabled: opened,
    staleTime: 0,
    gcTime: 0,
  });

  const remove = useMutation({
    // ⚠ The refusal is shown by `ErrorAlert` in the dialog — without `handled` a toast would be added.
    meta: { handled: true },
    mutationFn: (seen: SourceDeleteImpact) =>
      deleteSourceObject(kind, id, seen.version, { confirmName: typed, reason: reason.trim(), impactHash: seen.impactHash }),
    onSuccess: (accepted) => {
      for (const key of [DataSourcesQueryKey, SourceEntitiesQueryKey, queryKeys.calcSubjects.list(), SourceDeletionsQueryKey]) {
        void queryClient.invalidateQueries({ queryKey: key });
      }
      notifications.show({
        message: t('sources.delete.done', { name: impact.data?.name ?? '', date: formatDateTime(accepted.purgeAfter) }),
      });
      close();
      onDeleted?.();
    },
    onError: (error) => {
      // The list or the object changed — show the new list; the person decides again.
      if (error instanceof EcrApiError && error.problem.status === 409) {
        void impact.refetch();
      }
    },
  });
  const removeLoading = usePendingLoading(remove.isPending);

  function close(): void {
    setReason('');
    setTyped('');
    remove.reset();
    onClose();
  }

  const data = impact.data;
  const blocked = (data?.blockers.length ?? 0) > 0;
  const busy = (data?.running.length ?? 0) > 0;
  const ready = data !== undefined && !blocked && !busy && reason.trim().length > 0 && typed === data.name;

  return (
    <Modal
      opened={opened}
      onClose={close}
      size="xl"
      title={
        <Stack gap="xs">
          <Text fw={600} size="lg">
            {t(`sources.delete.title.${kind}`, { name: data?.name ?? name ?? '' })}
          </Text>
          <Text size="sm" c="dimmed">
            {t('sources.delete.subtitle')}
          </Text>
        </Stack>
      }
      data-source-delete-dialog={kind}
    >
      {impact.isPending && <Loader size="sm" />}
      {impact.isError && <ErrorAlert error={impact.error} onRetry={() => void impact.refetch()} />}
      {data !== undefined && (
        <Stack gap="sm">
          <Alert color="statusWarning" data-source-delete-warning="">
            <Text size="sm">
              <Text span fw={600}>
                {t('sources.delete.warningLead')}
              </Text>{' '}
              {t('sources.delete.warning', { days: formatNumber(data.retentionDays) })}
            </Text>
          </Alert>

          {blocked ? (
            data.blockers.map((blocker) => (
              <Alert key={blocker.key} color="statusError" data-source-delete-blocker={blocker.key}>
                <Text size="sm">{t(blocker.key, { list: listOf(blocker.items) })}</Text>
              </Alert>
            ))
          ) : (
            <Alert color="statusSuccess" data-source-delete-allowed="">
              <Text size="sm">{t('sources.delete.allowed')}</Text>
            </Alert>
          )}

          {busy && (
            <Alert color="statusWarning" data-source-delete-busy="">
              <Text size="sm">{t('err.ECR-JOB-0409.deleteBusy', { list: listOf(data.running) })}</Text>
            </Alert>
          )}

          <SimpleGrid cols={4} spacing="xs" data-source-delete-counts="">
            {tiles(data).map((tile) => (
              <Paper key={tile.key} withBorder={false} bg="var(--mantine-color-default-hover)" p="xs" data-count={tile.key}>
                <Text fw={700}>{formatNumber(tile.value)}</Text>
                <Text size="xs" c="dimmed">
                  {t(`sources.delete.count.${tile.key}`)}
                </Text>
              </Paper>
            ))}
          </SimpleGrid>

          {GroupOrder.filter((kindOfGroup) => kindOfGroup !== 'entities' || kind === 'DataSource').map((kindOfGroup) => (
            <ImpactGroup key={kindOfGroup} kind={kindOfGroup} group={data.groups.find((g) => g.kind === kindOfGroup)} />
          ))}

          <Textarea
            label={t('sources.delete.reason')}
            placeholder={t('sources.delete.reasonPlaceholder')}
            value={reason}
            onChange={(event) => setReason(event.currentTarget.value)}
            maxLength={500}
            autosize
            minRows={2}
            required
            data-source-delete-reason=""
          />
          <TextInput
            label={t('sources.delete.confirmLabel', { name: data.name })}
            value={typed}
            onChange={(event) => setTyped(event.currentTarget.value)}
            autoComplete="off"
            spellCheck={false}
            required
            data-source-delete-confirm=""
          />

          {remove.error !== null && <ErrorAlert error={remove.error} />}

          <Group justify="space-between" wrap="nowrap">
            <Text size="sm">
              {onDeactivate !== undefined && (
                <>
                  {t('sources.delete.deactivateLead')}{' '}
                  <Anchor
                    component="button"
                    type="button"
                    size="sm"
                    onClick={() => {
                      close();
                      onDeactivate();
                    }}
                    data-source-delete-deactivate=""
                  >
                    {t('sources.delete.deactivate')}
                  </Anchor>
                </>
              )}
            </Text>
            <Group gap="xs" wrap="nowrap">
              <Button variant="default" onClick={close}>
                {t('common.cancel')}
              </Button>
              <Button
                color="statusError"
                disabled={!ready}
                loading={removeLoading}
                onClick={() => {
            if (!remove.isPending) remove.mutate(data);
          }}
                data-source-delete-submit=""
              >
                {t(`sources.delete.submit.${kind}`)}
              </Button>
            </Group>
          </Group>
        </Stack>
      )}
    </Modal>
  );
}

function ImpactGroup({
  kind,
  group,
}: {
  readonly kind: (typeof GroupOrder)[number];
  readonly group: SourceDeleteImpactGroup | undefined;
}): JSX.Element {
  const items = group?.items ?? [];
  const count = group?.count ?? 0;

  return (
    <Paper withBorder p="sm" data-source-delete-group={kind} data-count={count}>
      <Group justify="space-between" wrap="nowrap">
        <Text fw={600} size="sm">
          {t(`sources.delete.group.${kind}`)}
        </Text>
        <Text size="sm" c="dimmed">
          {formatNumber(count)}
        </Text>
      </Group>
      {items.length > 0 && (
        <Stack gap="xs" mt="xs" pl="sm">
          {items.slice(0, VisibleItems).map((item) => (
            <Group key={`${item.code}|${item.detail ?? ''}`} gap="xs" wrap="nowrap" data-source-delete-item={item.code}>
              <Text size="sm" ff="monospace">
                {item.code}
              </Text>
              {item.label !== null && item.label !== undefined && item.label !== item.code && (
                <Text size="sm" c="dimmed" truncate="end" maw={260}>
                  {item.label}
                </Text>
              )}
              <Text size="sm" c="dimmed">
                {detailOf(kind, item)}
              </Text>
              {item.status !== null && item.status !== undefined && (
                <Badge size="sm" variant="outline" tt="none" color={StatusColor[item.status] ?? 'gray'}>
                  {statusLabel(item.status)}
                </Badge>
              )}
            </Group>
          ))}
          {count > VisibleItems && (
            <Text size="xs" c="dimmed">
              {t('sources.delete.more', { count: formatNumber(count - VisibleItems) })}
            </Text>
          )}
        </Stack>
      )}
    </Paper>
  );
}

/** Stream: the server gives "months/results" as numbers — a label in the person's language. */
function detailOf(kind: string, item: SourceDeleteImpactItem): string {
  const detail = item.detail ?? '';
  if (kind === 'streams') {
    const [months = '0', results = '0'] = detail.split('/');
    return t('sources.delete.streamDetail', { months: formatNumber(Number(months)), results: formatNumber(Number(results)) });
  }

  // An entity path equal to the code is a repeat, not a detail (AC-0: "FlareDailyReport_V FlareDailyReport_V").
  return detail === item.code ? '' : detail;
}

/** Item state label (a closed set produced by the consequence collectors on the server). */
function statusLabel(status: string): string {
  return t(`sources.delete.status.${status}`);
}

function listOf(items: readonly SourceDeleteImpactItem[]): string {
  return items
    .slice(0, 20)
    .map((item) => (item.detail === null || item.detail === undefined || item.detail === '' ? item.code : `${item.code} (${item.detail})`))
    .join(', ');
}

function tiles(data: SourceDeleteImpact): { key: string; value: number }[] {
  const counts = data.counts;
  const known = new Set<string>(CountTiles.map(([table]) => table));
  const groups = (kind: string) => data.groups.find((g) => g.kind === kind)?.count ?? 0;
  const other = Object.entries(counts)
    .filter(([table]) => !known.has(table) && table !== 'ext.SourceEntity' && table !== 'calc.CalcSubject' && table !== 'ext.DataSource')
    .reduce((sum, [, value]) => sum + value, 0);

  return [
    ...(data.kind === 'DataSource' ? [{ key: 'entities', value: groups('entities') }] : []),
    { key: 'streams', value: groups('streams') },
    ...CountTiles.map(([table, key]) => ({ key, value: counts[table] ?? 0 })),
    { key: 'other', value: other },
  ];
}
