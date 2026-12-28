import { useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { Alert, Anchor, Button, Card, Checkbox, Group, Progress, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useParams } from 'react-router-dom';
import { apiFetch, EcrApiError } from '@/api/client';
import type { JobStatus } from '@/api/types';
import { useProjectPeriodName } from '@/features/projects/projectPeriodName';
import { isCalculationResultsQuery } from '@/features/methodologies/calculationResultsKey';
import { PollMs, badgeStateOf } from '@/features/workflow/jobFollow';
import { humanizeJobId } from '@/features/workflow/jobLabel';
import { useFocusAfterBusy } from '@/shared/a11y/focusHooks';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { RouteHeadingClass } from '@/shared/theme/routeHeading';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PageHeader } from '@/shared/ui/PageHeader';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { recalculateImpacted, registryImpact, type RegistryImpactItem, type RegistryImpactResponse } from './api';
import { monthQuery } from '@/shared/documentMonth';

/** The right required by `POST …/recalculate-impacted` (`RecalculateImpactedHandler.Permission`). */
export const RecalculatePermission = 'Calculation.Recalculate';

/** Who reads the registry: the code of `methodology:<code>`, the table of `formula:<sheet>.<table>`; another label — as is. */
export function viaLabel(via: string): string {
  if (via.startsWith('formula:')) return t('registries.impact.viaFormula', { table: via.slice('formula:'.length) });
  return via.startsWith('methodology:') ? via.slice('methodology:'.length) : via;
}

/**
 * Whether to keep polling the job.
 *
 * ⛔ The parent schedule (P4) is already `Succeeded` while the children are still computing (`effectiveState = FannedOut`):
 * the shared `pollInterval` rule looks only at `state` and would stop at "done" instead of
 * "not yet calculated" — the same defect `JobsPage` has already been through.
 */
export function impactPollInterval(status: JobStatus | undefined): number | false {
  if (status === undefined) return PollMs;

  return status.state === 'Queued' || status.state === 'Running' || status.effectiveState === 'FannedOut'
    ? PollMs
    : false;
}

/**
 * Polling interval of the job query, taking a read refusal into account.
 *
 * ⛔ L9-41: a refusal (`403` without the right to see the job, `404`) leaves `data` empty, and
 * `impactPollInterval(undefined)` means "not read yet, keep polling": the request repeated every
 * `PollMs` forever, although the card already says "could not read the state".
 *
 * ⚠ Only a client-class refusal (`4xx`) stops it: it will not pass by itself. A transient one (`5xx`, network
 * drop) in the middle of a job does not stop polling — otherwise progress would freeze and `onSettled`
 * would never fire (review AN-35, P3).
 */
export function impactJobRefetchInterval(state: {
  readonly status: 'pending' | 'error' | 'success';
  readonly data: JobStatus | undefined;
  readonly error: unknown;
}): number | false {
  const refused =
    state.status === 'error' &&
    state.error instanceof EcrApiError &&
    state.error.problem.status >= 400 &&
    state.error.problem.status < 500;

  return refused ? false : impactPollInterval(state.data);
}

/**
 * The document in THAT period which is affected.
 *
 * ⚠ Without `periodKey` the document page would open the current period, not the one whose results became stale.
 */
export function documentHref(item: Pick<RegistryImpactItem, 'documentId' | 'periodKey'>): string {
  return `/documents/${String(item.documentId)}?${monthQuery(item.periodKey)}`;
}

/** Query key of the affected list — separate from the registry data. */
function impactKey(code: string): readonly unknown[] {
  return ['registry-impact', code];
}

/**
 * State of the queued recalculation job: state, progress, message and the schedule summary.
 *
 * ⛔ "Could not read the state" is not "running": without the right to see the job (`GET /jobs/{id}` —
 * the author or `System.ViewHealth`) we show the identifier and the reason, not eternal progress.
 */
/** Longer than the Mantine modal transition (≈200 ms): after it the focus return has already happened. */
const FocusAfterModalMs = 300;

function ImpactJob({
  jobId,
  canOpenJobs,
  onSettled,
}: {
  readonly jobId: string;
  readonly canOpenJobs: boolean;
  readonly onSettled: () => void;
}): JSX.Element {
  const job = useQuery({
    queryKey: ['job', jobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId)}`),
    refetchInterval: (query) => impactJobRefetchInterval(query.state),
    retry: false,
  });

  const status = job.data;
  const fan = status?.fanOut;
  const settled = status !== undefined && impactPollInterval(status) === false;

  // ⛔ The recalculation finished (together with the children) — the documents are already fresh, and the server no longer
  // returns them. Without a re-read the list would show already recalculated documents as affected.
  useEffect(() => {
    if (settled) onSettled();
  }, [settled, onSettled]);

  // ⛔ After "Recalculate" the reason dialog closes, and the page button is `loading` for the duration of the request
  // (= `disabled`) — the focus fell to `<body>`, and the reader did not learn about the queued job. Now the focus goes to
  // the job card heading: it is announced, and the next `Tab` leads to the link to the job.
  const heading = useRef<HTMLParagraphElement>(null);

  // ⚠ With a delay: the reason dialog (`ReasonModal`) returns focus to the page button with its own transition
  // timer, and with a fast server response this timer fired AFTER focus moved to the heading and
  // took it back (found when merging with `dev/integration`, where the dialog is already behind `import()`).
  useEffect(() => {
    const timer = window.setTimeout(() => heading.current?.focus(), FocusAfterModalMs);
    return () => window.clearTimeout(timer);
  }, [jobId]);

  return (
    <Card withBorder data-impact-job={jobId}>
      <Stack gap="xs">
        <Group justify="space-between">
          <Text ref={heading} tabIndex={-1} fw={600} className={RouteHeadingClass} data-impact-job-heading="">
            {t('registries.impact.jobQueued', { jobId: humanizeJobId(jobId) })}
          </Text>
          {status !== undefined && <StatusBadge kind="job" state={badgeStateOf(status)} />}
        </Group>

        {job.isError && (
          <Text size="sm" c="dimmed" data-impact-job-state="unknown">
            {t('registries.impact.jobUnreadable')}
          </Text>
        )}

        {status !== undefined && (
          <>
            <Progress
              value={status.percent}
              animated={status.state === 'Running'}
              aria-label={t('registries.impact.progress')}
            />
            {status.message !== null && <Text size="sm">{status.message}</Text>}
            {fan !== null && fan !== undefined && (
              <Text size="sm" data-impact-fanout={status.effectiveState ?? ''}>
                {t('jobs.fanOutProgress', { total: fan.total, done: fan.succeeded, failed: fan.failed })}
              </Text>
            )}
          </>
        )}

        {/* ⚠ The queue screen opens only with `System.ViewHealth`: a link without the right is a path to 403. */}
        {canOpenJobs && (
          <Anchor component={Link} to={`/admin/jobs?id=${encodeURIComponent(jobId)}`} size="sm">
            {t('registries.impact.openJob')}
          </Anchor>
        )}
      </Stack>
    </Card>
  );
}

/**
 * Impact of a registry edit (RT-25, FEATURE-REGISTRY-TABLES §5.10): documents of OPEN periods whose
 * results are computed by a methodology that reads the registry, and queuing their recalculation.
 *
 * ⛔ A recalculation is never queued automatically (`R-14`): one composition edit is dozens of saves, and the run
 * budget is limited (`D-63`). So the action is a person's button with a mandatory reason.
 *
 * A month closed for input is here only while it can be recalculated (the project window is open): the server
 * leaves out the others, because offering them would promise a recalculation that will not happen.
 *
 * ⚠ Nothing selected — all available are recalculated (`documentIds: null`); something selected — only those.
 */
export function RegistryImpactPage(): JSX.Element {
  const { code = '' } = useParams<{ code: string }>();
  const session = useSession();
  const client = useQueryClient();
  const [selected, setSelected] = useState<ReadonlySet<number>>(new Set());
  const [asking, setAsking] = useState(false);
  const [jobId, setJobId] = useState<string | null>(null);

  const impact = useQuery({
    queryKey: impactKey(code),
    queryFn: () => registryImpact(code),
    enabled: code !== '',
  });

  const periodName = useProjectPeriodName((impact.data?.items.length ?? 0) > 0);
  const refreshAfterRecalculation = useCallback((): void => {
    void client.invalidateQueries({ queryKey: impactKey(code) });
    void client.invalidateQueries({ predicate: isCalculationResultsQuery });
  }, [client, code]);

  // ⛔ L9-35: the selection lives longer than the list — after a recalculation or someone else's edit the selected document disappears
  // from the server response, while its id stayed in `selected` and went into the next request (422). So both the button
  // label and the request body count only those selected that are in the current list.
  const effective = [...selected]
    .filter((id) => impact.data?.items.some((item) => item.documentId === id) === true)
    .sort((a, b) => a - b);

  // ⛔ "Nothing selected" (→ all) and "the selection vanished" are different states: the latter never widens to
  // recalculating all affected (run budget, D-63, R-14).
  const selectionGone = selected.size > 0 && effective.length === 0;

  // ⚠ Outside the reason dialog a vanished selection is simply reset: the button honestly says "all", and pressing it is
  // a deliberate choice. Under an open dialog it is not: there the decision is made by `onConfirm` below.
  useEffect(() => {
    if (selectionGone && !asking) setSelected(new Set());
  }, [selectionGone, asking]);

  // L9-01: the queuing refusal is shown by `ErrorAlert` below (`recalculate.error`) — without `handled` the global net
  // added a second toast for the same refusal.
  const recalculate = useMutation({
    meta: { handled: true },
    mutationFn: (reason: string) =>
      recalculateImpacted(code, { documentIds: selected.size === 0 ? null : effective, reason }),
    onSuccess: (accepted) => {
      setJobId(accepted.jobId);
      // ⚠ The queued documents are recalculated and will disappear from the list: the selection does not survive queuing.
      setSelected(new Set());
      // ⚠ The affected list and the "registry changed" banner in the results panel read the cache: without
      // invalidation they show the state BEFORE queuing the recalculation (RT-25). Once more when the job
      // finishes (`ImpactJob.onSettled`): only then do the recalculated documents disappear from the list.
      refreshAfterRecalculation();
    },
  });

  // ⚠ Queuing refusal: focus back to the button (next to `ErrorAlert`), not to `<body>`.
  const recalculateFocus = useFocusAfterBusy(recalculate.isPending);

  const canRecalculate = can(session.data, RecalculatePermission);
  const canOpenJobs = can(session.data, 'System.ViewHealth');
  const hasItems = (impact.data?.items.length ?? 0) > 0;

  function toggle(documentId: number, on: boolean): void {
    setSelected((current) => {
      const next = new Set(current);
      if (on) next.add(documentId);
      else next.delete(documentId);
      return next;
    });
  }

  return (
    <>
      <PageHeader
        title={t('registries.impact.title')}
        meta={code}
        back={{ label: t('registries.data.back'), href: `/admin/registries?code=${encodeURIComponent(code)}` }}
        actions={
          canRecalculate && (
            <Button
              ref={recalculateFocus.ref}
              disabled={!hasItems}
              loading={recalculate.isPending}
              onClick={() => setAsking(true)}
              data-impact-recalculate=""
            >
              {effective.length === 0
                ? t('registries.impact.recalculateAll')
                : t('registries.impact.recalculateSelected', { count: effective.length })}
            </Button>
          )
        }
      />

      <Stack gap="md">
        <Text size="sm" c="dimmed">
          {t('registries.impact.hint')}
        </Text>

        {/* ⛔ `L10`: the queuing refusal is visible with the server code and text, not as a toast that disappears. */}
        <ErrorAlert error={recalculate.error} />

        {jobId !== null && (
          <ImpactJob jobId={jobId} canOpenJobs={canOpenJobs} onSettled={refreshAfterRecalculation} />
        )}

        <AsyncBoundary<RegistryImpactResponse>
          isPending={impact.isPending}
          error={impact.error}
          data={impact.data}
          isEmpty={(page) => page.items.length === 0}
          emptyTitle={t('registries.impact.empty')}
          emptyHint={t('registries.impact.emptyHint')}
          skeleton="table"
          onRetry={() => void impact.refetch()}
        >
          {(page) => (
            <Stack gap="xs">
              <Text size="sm" data-impact-count="">
                {t('registries.impact.count', { shown: page.items.length, total: page.total })}
              </Text>

              {/* ⚠ The sample hit the server ceiling: there are more real documents than `total`. */}
              {page.truncated && (
                <Alert color="statusWarning" data-impact-truncated="">
                  {t('registries.impact.truncated')}
                </Alert>
              )}

              <Table striped withTableBorder aria-label={t('registries.impact.title')}>
                <Table.Thead>
                  <Table.Tr>
                    {canRecalculate && <Table.Th aria-label={t('registries.impact.select')} />}
                    <Table.Th>{t('registries.impact.document')}</Table.Th>
                    <Table.Th>{t('registries.impact.period')}</Table.Th>
                    <Table.Th>{t('periods.state')}</Table.Th>
                    <Table.Th>{t('registries.impact.via')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {page.items.map((item: RegistryImpactItem) => (
                    <Table.Tr key={`${String(item.documentId)}:${String(item.periodKey)}`} data-impact-row={item.documentId}>
                      {canRecalculate && (
                        <Table.Td>
                          <Checkbox
                            aria-label={t('registries.impact.selectDocument', { document: item.businessKey })}
                            checked={selected.has(item.documentId)}
                            onChange={(event) => toggle(item.documentId, event.currentTarget.checked)}
                          />
                        </Table.Td>
                      )}
                      <Table.Td>
                        <Anchor
                          component={Link}
                          to={documentHref(item)}
                        >
                          {item.businessKey}
                        </Anchor>
                      </Table.Td>
                      <Table.Td>{periodName(item.periodKey, item.projectId === undefined ? null : { projectId: item.projectId })}</Table.Td>
                      <Table.Td>
                        <StatusBadge kind="period" state={item.periodState} />
                      </Table.Td>
                      <Table.Td>{item.via.map(viaLabel).join(', ')}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Stack>
          )}
        </AsyncBoundary>
      </Stack>

      <ReasonModal
        opened={asking}
        title={t('registries.impact.recalculateTitle')}
        label={t('workflow.reason')}
        description={t('registries.impact.recalculateHint')}
        confirmLabel={t('registries.impact.recalculateConfirm')}
        isPending={recalculate.isPending}
        onConfirm={(reason) => {
          setAsking(false);

          // ⛔ The list was re-read while the reason dialog was open, and the selected documents are no longer in it:
          // the request is not sent, the selection is reset — the button now says "all", and that is a separate decision of the person.
          if (selectionGone) {
            setSelected(new Set());
            return;
          }

          recalculateFocus.arm();
          recalculate.mutate(reason);
        }}
        onClose={() => setAsking(false)}
      />
    </>
  );
}
