import { useState, type JSX, type ReactNode } from 'react';
import { Anchor, Box, Button, Card, Group, Skeleton, Stack, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { routes } from '@/app/routes';
import { JobWindowsTab } from '@/features/jobs/windows/jobWindowsApi';
import type { components } from '@/api/schema';
import type { HealthReport } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Banner } from '@/shared/ui/Banner';
import { KeyValue } from '@/shared/ui/KeyValue';
import { showApiError, showDone } from '@/shared/ui/notify';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatusBadge, statusKey } from '@/shared/ui/StatusBadge';
import { readTime } from '@/shared/ui/NotReadAgain';
import { Timestamp } from '@/shared/ui/Timestamp';
import { hasText, t } from '@/shared/i18n';
import { formatNumber } from '@/shared/format/number';
import { fetchReadiness, type Readiness } from '@/pages/admin/healthReadiness';
import { OrphanedAssignmentsBanner } from '@/pages/admin/OrphanedAssignmentsBanner';
import { ProblemSources } from '@/pages/admin/ProblemSources';
import { ViewsWithoutNames } from '@/pages/admin/ViewsWithoutNames';
import './healthPage.css';

type SystemFacts = components['schemas']['SystemFactsResponse'];
type HealthCheck = HealthReport['checks'][number];

/**
 * Command for the DBA → clipboard (`BE-18`, decision `D15-12`).
 *
 * ⛔ The button does NOT create partitions: the application does not execute DDL (`D-66`). It only
 * puts into the clipboard the text the server returns as `text/plain`.
 *
 * ⚠ Bare `fetch`, not `apiFetch`: the latter parses the body as JSON and would fail on plain
 * text. A refusal is shown either way — both network and clipboard
 * (without HTTPS or permission `navigator.clipboard` is unavailable or throws).
 */
async function copyPartitionScript(): Promise<void> {
  try {
    const response = await fetch('/api/v1/health/partitions/script', { credentials: 'include' });

    if (!response.ok) throw new Error(`${response.status} ${response.statusText}`.trim());

    await navigator.clipboard.writeText(await response.text());
    showDone(t('health.partitionScriptCopied'));
  } catch (error) {
    showApiError(error);
  }
}

/** Text → clipboard; a clipboard refusal (without HTTPS or permission) is shown. */
async function copyText(text: string, done: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(text);
    showDone(done);
  } catch (error) {
    showApiError(error);
  }
}

interface DiagnosticsInput {
  readonly ready: Readiness | undefined;
  readonly db: HealthReport | undefined;
  readonly facts: SystemFacts | undefined;
  readonly checkedAt: string | null;
}

/**
 * «Copy diagnostics» (`UI-39`, acceptance item 3): only non-secret facts.
 *
 * ⛔ A whitelist, not «everything that came»: the description and `data` of each check
 * are taken from `/health/ready` — the same report as anonymous monitoring
 * (`HealthResponse.WriteReadyAsync`: `db` details are cut out, the exception text
 * is replaced with a neutral phrase, `A2-11`). From `/health/db` — only the fields
 * of `FieldLabelKeys` (edition, mode, RCSI, filegroups, partitions); certificate
 * thumbprints and other service keys do not get there. No user
 * name, no connection string, no Correlation ID.
 *
 * ⚠ Labels are constant English identifiers, not a translation: the text goes into a
 * support ticket, and it must read the same from any interface language.
 */
export function diagnostics({ ready, db, facts, checkedAt }: DiagnosticsInput): string {
  const lines = [`ECR diagnostics · ${checkedAt ?? 'not checked'}`];

  // ⚠ The state is the raw enum member (`Healthy`/`Degraded`/`Unhealthy`), not the label of
  // `StatusBadge`: it is NOT screen text (the «state as text» rule, `eslint.config.js`),
  // but diagnostics for a ticket that is compared between installations — just like
  // the `response.status` exception in the same rule.
  if (ready !== undefined) {
    const { status: overall } = ready.report;

    lines.push(`Overall: ${overall}${ready.ready ? '' : ' (not ready)'}`);

    for (const { name, status, description } of ordered(ready.report.checks)) {
      lines.push(`${name}: ${status}${description === null ? '' : ` · ${description}`}`);
    }
  }

  const fields = db === undefined ? null : details(db);

  for (const key of Object.keys(FieldLabelKeys)) {
    if (fields !== null && key in fields) lines.push(`db.${key}: ${fieldValue(fields[key])}`);
  }

  if (typeof facts?.productVersion === 'string') {
    lines.push(`Version: ${facts.productVersion}`);
    lines.push(`Started: ${facts.startedAt}`);
    lines.push(`Environment: ${facts.environment}`);
    lines.push(
      `Notifications: ${facts.notificationTransport.isConfigured ? (facts.notificationTransport.kind ?? 'configured') : 'not configured'}`,
    );
    if (facts.logDirectory !== null) lines.push(`Log folder: ${facts.logDirectory}`);

    const calculations = (facts as Partial<SystemFacts>).calculations;
    if (calculations !== undefined) {
      // One line per source template — into the support copy, in the server language.
      for (const { templateCode, state: gate, approvedMonths, warning } of calculations.sourceDocuments ?? []) {
        lines.push(
          `SourceDocument ${templateCode}: ${gate} · approved months: ${approvedMonths == null ? 'n/a' : String(approvedMonths)}${warning ? ' · WARNING: unapproved source' : ''}`,
        );
      }
    }
  }

  return lines.join('\n');
}

/**
 * Section order — as in the mockup (`screens-ops.js`, `/admin/health`): first
 * «Database / Background jobs / Data sources», then the rest of the checks in the
 * order in which the server returned them.
 */
const SectionOrder = ['db', 'jobs', 'sources'];

function ordered(checks: readonly HealthCheck[]): HealthCheck[] {
  const rank = (name: string): number => {
    const index = SectionOrder.indexOf(name);

    return index === -1 ? SectionOrder.length : index;
  };

  // ⚠ `sort` is stable: unknown checks stay in server order.
  return [...checks].sort((a, b) => rank(a.name) - rank(b.name));
}

/**
 * ✎ C-08: the `/health/ready` report with the `db` check description from `/health/db` (full, for the administrator). No full
 * description (the request is still running or failed, there is no `db` check there) — the report as is.
 */
export function withDbDescription(
  ready: HealthReport | undefined,
  db: HealthReport | undefined,
): HealthReport | undefined {
  const full = db?.checks.find((check) => check.name === 'db')?.description;

  if (ready === undefined || full === undefined || full === null || full === '') return ready;

  // ⚠ Only neutral server phrases (`PublicHealthReason.Generic`, `.CheckFailed`): a specific reason that `/health/ready`
  // already named is not overridden.
  const redacted = (text: string | null): boolean =>
    text !== null && NeutralDbDescriptions.has(text.trim().toLowerCase());

  return {
    ...ready,
    checks: ready.checks.map((check) =>
      check.name === 'db' && redacted(check.description) ? { ...check, description: full } : check,
    ),
  };
}

/** Neutral `PublicHealthReason` phrases (server, `Ecr.Api/Health`) in place of the `db` check description in `/health/ready`. */
const NeutralDbDescriptions: ReadonlySet<string> = new Set([
  'details are available to administrators',
  'check failed; details are in the service log',
]);

/**
 * Reasons for the banner (`UI-39`, acceptance item 1): `Unhealthy` before
 * `Degraded`, within a tone — section order.
 *
 * ✎ F30: all of them. The banner used to name the first one, so with four yellow parts a person repaired one and found the
 * banner still there.
 */
function problemsOf(checks: readonly HealthCheck[]): HealthCheck[] {
  const sorted = ordered(checks).filter((check) => check.status !== 'Healthy');

  return [
    ...sorted.filter((check) => check.status === 'Unhealthy'),
    ...sorted.filter((check) => check.status !== 'Unhealthy'),
  ];
}

/**
 * Operations dashboard (`UI-39`, mockup `docs/design/hybrid/screens-ops.js`,
 * `/admin/health`; `KIT.md` §3 «page without a table»).
 *
 * On top — one «what is wrong» banner with every reason, below — a section per
 * check: name, `StatusBadge`, one server sentence and, for the database, a list
 * of details. Header actions — «Check now» and «Copy diagnostics».
 *
 * ⚠ `/health/db` returns **details**: SQL Server edition, RCSI state,
 * filegroups, partition headroom and the list of what is unavailable in this mode
 * (ARCH-7 item 5). A summary «green» without these fields would be a promise that cannot
 * be verified: a system on Express is formally alive and yet cannot do
 * half of what the regulation is designed for.
 */
export function HealthPage(): JSX.Element {
  // ⛔ `fetchReadiness`, not `apiFetch`: a `503` with a report is a system state,
  // not a request failure (audit U2, see `healthReadiness.ts`).
  const ready = useQuery({
    queryKey: ['health', 'ready'],
    queryFn: fetchReadiness,
    refetchInterval: 30_000,
  });

  const db = useQuery({
    queryKey: ['health', 'db'],
    queryFn: () => apiFetch<HealthReport>('/health/db'),
    refetchInterval: 60_000,
  });

  // ⚠ No `refetchInterval`: version, start time and environment do not change while
  // the process is alive, and the page will see a restart on the next open anyway.
  const facts = useQuery({
    queryKey: ['health', 'facts'],
    queryFn: () => apiFetch<SystemFacts>('/api/v1/health/facts'),
  });

  // N4-07: `refetch()` does not throw — the failure is carried by the result's `isError`; the «checked» toast only when ALL three
  // requests succeeded, and pressing again while the check runs starts nothing.
  const [checking, setChecking] = useState(false);
  const checkNow = async (): Promise<void> => {
    if (checking) return;
    setChecking(true);

    try {
      const results = await Promise.all([ready.refetch(), db.refetch(), facts.refetch()]);
      const failed = results.find((result) => result.isError);

      if (failed === undefined) showDone(t('health.checkedNow'));
      else showApiError(failed.error);
    } finally {
      setChecking(false);
    }
  };

  // ✎ C-08: `/health/ready` for the `db` check ALWAYS returns a neutral phrase («Details are available to administrators»,
  // A2-11) — even after login; the full description comes only from `/health/db` (by right). The page is for the administrator, so
  // the phrase is replaced with the full description when it exists.
  const report = withDbDescription(ready.data?.report, db.data);
  const problems = report === undefined ? [] : problemsOf(report.checks);
  const problem = problems[0];
  // F322: the poll failed, so the states are those of the last answer and must not look like the present ones.
  const oldSince = ready.error === null ? null : ready.dataUpdatedAt;
  const checkedAt = ready.dataUpdatedAt > 0 ? new Date(ready.dataUpdatedAt).toISOString() : null;
  const dbCheck = report?.checks.find((check) => check.name === 'db');

  return (
    <>
      <PageHeader
        title={t('health.title')}
        description={t('health.subtitle')}
        /* ⚠ The summary status and the status of each check — ONE dictionary
           (`health`), so the color decision is also one, in the set. Until then they were
           painted by this page's own `badgeColor` — the fifth of five
           divergent copies of such a decision (list — in the header
           `StatusBadge.tsx`). */
        badge={report === undefined ? null : <CheckState state={report.status} since={oldSince} />}
        primary={{ label: t('health.checkNow'), onClick: () => void checkNow(), disabled: checking }}
        secondary={[
          {
            label: t('health.copyDiagnostics'),
            onClick: () =>
              void copyText(
                diagnostics({ ready: ready.data, db: db.data, facts: facts.data, checkedAt }),
                t('health.diagnosticsCopied'),
              ),
          },
        ]}
      />

      <Stack gap="md" maw={1080}>
        {/* ⛔ The banner — only when something is really wrong: «Warnings appear only when
            there is something to do» (mockup). A `503` with a report adds a «not
            ready» line (audit U2) to the same banner, not a second strip. */}
        {report !== undefined && (problem !== undefined || ready.data?.ready === false) && (
          <Banner
            tone={problem?.status === 'Unhealthy' || ready.data?.ready === false ? 'danger' : 'warning'}
            testId="health-banner"
            title={
              problem === undefined
                ? t('health.notReady')
                : problems.length === 1
                  ? t('health.banner.title', { check: checkLabel(problem.name) })
                  : t('health.banner.titleMany', { count: String(problems.length) })
            }
            text={
              problem === undefined ? undefined : (
                <Stack gap="xs">
                  {problems.length === 1
                    ? problem.description !== null && <Text size="sm">{problem.description}</Text>
                    : problems.map((part) => (
                        <Text key={part.name} size="sm" data-health-problem={part.name}>
                          {part.description === null
                            ? checkLabel(part.name)
                            : `${checkLabel(part.name)}: ${part.description}`}
                        </Text>
                      ))}
                  {ready.data?.ready === false && (
                    <Text size="sm" data-health-not-ready="">
                      {t('health.notReady')}
                    </Text>
                  )}
                </Stack>
              )
            }
          />
        )}

        {/* ⚠ The database section stands OUTSIDE the `ready` boundary: `/health/db` details are
            a separate request, and its response is visible even when the summary
            report failed (`FV-B3 partial`). */}
        <HealthSection
          id="db"
          title={dbCheck === undefined ? t('health.database') : checkLabel('db')}
          check={dbCheck}
          oldSince={oldSince}
          extra={
            <Group>
              <Button variant="default" size="xs" onClick={() => void copyPartitionScript()}>
                {t('health.copyPartitionScript')}
              </Button>
            </Group>
          }
        >
          {/* ⚠ Mode limitations are shown as a list, not hidden: it is by
              them that one sees why archiving does not work at night or why there is no partition
              headroom. */}
          <AsyncBoundary<HealthReport>
            isPending={db.isPending}
            error={db.error}
            data={db.data}
            isEmpty={(dbReport) => details(dbReport) === null}
            emptyTitle={t('health.noDbDetails')}
            skeleton="table"
            onRetry={() => void db.refetch()}
          >
            {(dbReport) => {
              const dbDetails = details(dbReport) ?? {};

              return (
                <Stack gap="sm">
                  {/* ✎ PSS-L6b: rows in the edge partitions are a hint (info), not a failure: the DB status does not change because of it
                      (runbook §7.5). The `edge*` fields do not get into the list — this note shows them. */}
                  {dbDetails.edgeWarning === true && (
                    <Banner
                      tone="info"
                      testId="health-db-edge-warning"
                      title={t('health.db.edgeWarning.title')}
                      text={
                        <Stack gap="xs">
                          <Text size="sm">{t('health.db.edgeWarning.text')}</Text>
                          {typeof dbDetails.edgeRowsFirst === 'number' && typeof dbDetails.edgeRowsLast === 'number' && (
                            <Text size="sm">
                              {t('health.db.edgeWarning.rows', {
                                first: dbDetails.edgeRowsFirst,
                                last: dbDetails.edgeRowsLast,
                              })}
                            </Text>
                          )}
                        </Stack>
                      }
                    />
                  )}
                  <Box className="ecr-health-kv">
                    <KeyValue
                      items={Object.entries(dbDetails)
                        .filter(([key]) => !EdgeFields.has(key))
                        .map(([key, value]) => ({
                          label: fieldLabel(key),
                          value: displayValue(key, value),
                        }))}
                    />
                  </Box>
                </Stack>
              );
            }}
          </AsyncBoundary>
        </HealthSection>

        {/*
         * ⛔ Via `<AsyncBoundary>`, not via `?? {}`. It was exactly `?? {}` that was
         * `A7-04`: a failed request gave an empty dashboard, and an empty dashboard and
         * a healthy system looked the same. Here empty ≠ error (`FR-14.22`).
         */}
        {/* ⚠ First visit: the `/health/ready` report gathers all server checks and may take seconds. While
            it runs, the page already stands in place — header, database section and section skeletons shaped like
            the real ones, not a single «Loading…» line (RC19 acceptance: 12–16 s looked like a hang). */}
        {ready.isPending && <HealthChecksSkeleton />}
        {!ready.isPending && (
          <AsyncBoundary<HealthReport>
            isPending={false}
            error={ready.error}
            data={report}
            isEmpty={(value) => value.checks.length === 0}
            emptyTitle={t('health.noChecks')}
            emptyHint={t('health.noChecksHint')}
            onRetry={() => void ready.refetch()}
          >
            {(value) => (
              <Stack gap="md">
                {ordered(value.checks)
                  .filter((check) => check.name !== 'db')
                  .map((check) => (
                    /* ⛔ The heading is `checkLabel`, not `{check.name}` (`U-14`):
                       `db`, `jobs`, `sources` are internal identifiers from
                       `Program.cs` (`AddCheck<…>("db", …)`). */
                    <HealthSection
                      key={check.name}
                      id={check.name}
                      title={checkLabel(check.name)}
                      check={check}
                      oldSince={oldSince}
                      extra={ScheduledCards.has(check.name) ? <JobWindowsLink /> : undefined}
                    >
                      {check.name === 'sources' && <ProblemSources data={check.data} />}
                      {check.name === 'reportviews' && <ViewsWithoutNames data={check.data} />}
                    </HealthSection>
                  ))}
              </Stack>
            )}
          </AsyncBoundary>
        )}

        {/* A source document of the current year exists, but the gate is still `any`, or it is `approvedOnly` and a month with data is
            not approved. One banner per source; the text depends on the gate. */}
        {sourceDocuments(facts.data).filter((source) => source.warning).map(sourceDocumentBanner)}

        {/* ✎ access-gaps AC-19: handovers with a disabled issuer do not work — the count and rebinding to owners. */}
        <OrphanedAssignmentsBanner />

        {/* ⚠ Reference facts, not screen content: while they are absent (still loading,
            failure, a response of the wrong shape) — the section is not drawn at all
            (`D15-06`), and two boundaries nearby already speak of the real trouble. */}
        {typeof facts.data?.productVersion === 'string' && (
          <Card withBorder component="section" aria-labelledby="health-facts-h" data-health-facts="">
            <Stack gap="sm">
              <Title order={2} size="h4" fz="md" id="health-facts-h">
                {t('health.facts')}
              </Title>
              <Box className="ecr-health-kv">
                <KeyValue
                  items={[
                    ...factItems(facts.data),
                    {
                      label: t('health.checkedAt'),
                      value: checkedAt === null ? null : <Timestamp value={checkedAt} />,
                    },
                  ]}
                />
              </Box>
            </Stack>
          </Card>
        )}
      </Stack>
    </>
  );
}

/** Check section skeletons (`jobs`, `sources`, `worker`): a card with a heading and two rows. */
function HealthChecksSkeleton(): JSX.Element {
  return (
    <Stack gap="md" data-testid="health-checks-skeleton" aria-busy="true">
      <Text size="sm" c="dimmed" role="status">
        {t('health.checking')}
      </Text>
      {[0, 1, 2].map((index) => (
        <Card key={index} withBorder>
          <Stack gap="xs">
            <Skeleton height={18} width="30%" />
            <Skeleton height={12} width="80%" />
          </Stack>
        </Card>
      ))}
    </Stack>
  );
}

interface HealthSectionProps {
  readonly id: string;
  readonly title: string;
  readonly check: HealthCheck | undefined;
  /** When the answer with this check was read, if it is not the present one. */
  readonly oldSince: number | null;
  readonly children?: ReactNode;
  readonly extra?: ReactNode;
}

/**
 * Check section (`screens-ops.js`, `sec(…)`): heading, `StatusBadge`
 * (quiet for `Healthy`), response time on the right, one sentence in plain language.
 *
 * ⚠ The sentence is the description of the check ITSELF from the server (catalog row, `health.*` in
 * `09-seed.sql`), not invented by the client: the client does not know why `Degraded`.
 */
/**
 * ✎ integ-job-windows-screen (AC-4): cards of nightly jobs whose time is set by the administrator — a link to the schedules tab
 * of the jobs screen instead of the config key (`Calculations:SupersededPurge:NightWindow`). Card names are identifiers
 * of `/health/ready` checks, not a job list (the server returns that).
 */
const ScheduledCards: ReadonlySet<string> = new Set(['calcpurge', 'consistency']);

/** «Change the night window» link to the schedules tab of the jobs screen. */
function JobWindowsLink(): JSX.Element {
  return (
    <Anchor component={Link} to={`${routes.adminJobs.path}?tab=${JobWindowsTab}`} size="sm" data-health-job-windows-link="">
      {t('health.jobWindowsLink')}
    </Anchor>
  );
}

/** A state of now is a badge; one of a former answer (`since`) is a muted text with its time: an old «healthy» must not be green. */
function CheckState({ state, since, quiet }: {
  readonly state: string;
  readonly since: number | null;
  readonly quiet?: boolean | undefined;
}): JSX.Element {
  if (since === null) return <StatusBadge kind="health" state={state} quiet={quiet} />;

  return (
    <Text span size="sm" c="dimmed" data-old-state={state}>
      {t('health.stateAsOf', { state: t(statusKey('health', state)), time: readTime(since) })}
    </Text>
  );
}

function HealthSection({ id, title, check, oldSince, children, extra }: HealthSectionProps): JSX.Element {
  const headingId = `health-${id}-h`;

  return (
    <Card withBorder component="section" aria-labelledby={headingId} data-health-section={id}>
      <Stack gap="sm">
        <Group gap="sm" wrap="wrap">
          {/* ⚠ `order={2}` under the page h1 (axe `heading-order`, a11y pass
              batch-4: it was h1 → h4); `size="h4"` keeps the mockup's look. */}
          <Title order={2} size="h4" fz="md" id={headingId}>
            {title}
          </Title>
          {check !== undefined && (
            <CheckState state={check.status} since={oldSince} quiet={check.status === 'Healthy'} />
          )}
          {check !== undefined && check.durationMs > 0 && (
            <Text size="xs" c="dimmed" ff="monospace" ml="auto">
              {t('health.durationMs', { ms: Math.max(1, Math.round(check.durationMs)) })}
            </Text>
          )}
        </Group>
        {check?.description != null && <Text>{check.description}</Text>}
        {children}
        {extra}
      </Stack>
    </Card>
  );
}

/**
 * Process facts as pairs for `KeyValue`.
 *
 * ⛔ «Not configured» is TEXT, not a skipped row: a missing transport
 * means notifications accumulate in the queue and go nowhere, and this is exactly what the
 * administrator must read. But «configured» without a transport kind gives no row —
 * there is nothing to name (`KeyValue` does not draw a pair without a value).
 */
function factItems(facts: SystemFacts): { label: string; value: ReactNode }[] {
  const transport = facts.notificationTransport;

  return [
    { label: t('health.facts.productVersion'), value: facts.productVersion },
    /*
     * ⛔ `Timestamp`, not a bare `formatDateTime`: this was the ONLY place in the
     * application where a moment was already formatted — and for that reason the only one where the exact
     * value was actually LOST. «Sep 19, 2026, 6:51 PM» in a system
     * help is fine while the administrator just looks; once they reconcile
     * the start time with a log or a ticket, the form rounded to a minute
     * becomes unusable. Now the exact string stays in `dateTime`/`title`.
     *
     * ⚠ `SystemFactsResponse.startedAt` is NOT nullable (`schema.d.ts:12390`),
     * so a dash will not appear here — and if it did, it would violate
     * `D15-06`, which `KeyValue` enforces by the ABSENCE of a row. This is a real
     * contradiction between two components of the set: `Timestamp` by default
     * draws a dash, `KeyValue` does not tolerate a dash. Here it does not arise — and this is
     * named so that the next person who puts a `Timestamp` into a `KeyValue` with a
     * nullable field sees the trap before falling into it.
     */
    { label: t('health.facts.startedAt'), value: <Timestamp value={facts.startedAt} /> },
    { label: t('health.facts.environment'), value: facts.environment },
    {
      label: t('health.facts.notificationTransport'),
      value: transport.isConfigured ? transport.kind : t('health.facts.transportNotConfigured'),
    },
    // `null` — the log file is not written; `KeyValue` does not draw a pair without a value.
    { label: t('health.facts.logDirectory'), value: facts.logDirectory },
    // One row per source template that is read; nothing is read — no rows (`D15-06`).
    ...sourceDocuments(facts).map((source) => ({
      label: t('health.facts.hse400Source', { template: source.templateCode }),
      value: sourceDocumentValue(source),
    })),
  ];
}

type SourceDocumentFacts = SystemFacts['calculations']['sourceDocuments'][number];

/** Source facts; an old server process without the field — none. */
function sourceDocuments(facts: SystemFacts | undefined): readonly SourceDocumentFacts[] {
  const calculations = (facts as Partial<SystemFacts> | undefined)?.calculations as Partial<SystemFacts['calculations']> | undefined;

  return calculations?.sourceDocuments ?? [];
}

/**
 * «Approved months only · approved 11 of 12». An unknown gate state is shown with the server label, not an invented translation.
 */
function sourceDocumentValue({ state, approvedMonths }: SourceDocumentFacts): string {
  const label =
    state === 'approvedOnly'
      ? t('health.facts.hse400Source.approvedOnly')
      : state === 'any'
        ? t('health.facts.hse400Source.any')
        : state;

  return approvedMonths == null ? label : `${label} · ${t('health.facts.hse400Source.approvedMonths', { count: approvedMonths })}`;
}

/** The warning banner of one source; the text depends on the gate state (`any` / `approvedOnly`). */
function sourceDocumentBanner({ templateCode, state }: SourceDocumentFacts): JSX.Element {
  return (
    <Banner
      key={templateCode}
      tone="warning"
      testId="health-source-document-warning"
      title={t('health.hse400SourceWarning.title', { template: templateCode })}
      text={
        <Text size="sm">
          {state === 'approvedOnly'
            ? t('health.hse400SourceWarning.textApprovedOnly', { template: templateCode })
            : t('health.hse400SourceWarning.textAny', { template: templateCode })}
        </Text>
      }
    />
  );
}

/**
 * Database check details.
 *
 * ⚠ Search by the name `db`, not by position: `/health/db` today contains one
 * check, but positional access would silently break at the very first second one.
 */
function details(report: HealthReport): Record<string, unknown> | null {
  const check = report.checks.find((candidate) => candidate.name === 'db');

  return check === undefined || Object.keys(check.data).length === 0 ? null : check.data;
}

/**
 * Technical field name of `/health/db` → catalog key with a human label.
 *
 * ⛔ Audit pass 8, lane6, item 7: before the fix the panel row showed literally
 * `edition`, `effectiveMode`, `rcsi` etc. (`DatabaseHealthCheck.cs` — a constant
 * camelCase dictionary) — not a catalog text in another language, but not
 * a label at all. Nine fields are fixed by the `/health/db` contract, so a map is here, not
 * guessing: an unknown field shows the key itself (the same fallback principle
 * as `reasonOf` in `permissions.ts` — better to show the field name
 * than invent a label).
 */
const FieldLabelKeys: Record<string, string> = {
  edition: 'health.database.edition',
  effectiveMode: 'health.database.effectiveMode',
  majorVersion: 'health.database.majorVersion',
  rcsi: 'health.database.rcsi',
  ceFeedbackForExpressions: 'health.database.ceFeedbackForExpressions',
  archiveBatchSize: 'health.database.archiveBatchSize',
  filegroups: 'health.database.filegroups',
  missingFilegroups: 'health.database.missingFilegroups',
  partitionsAhead: 'health.database.partitionsAhead',
  limitations: 'health.database.limitations',
  // Reference indicator R2: approximate row count of `ext.RawDataPoint` and the review threshold.
  rawDataPointRows: 'health.database.rawDataPointRows',
  rawDataPointWarnRows: 'health.database.rawDataPointWarnRows',
};

/** Row-count fields: shown with group separators (`20 000 000`), not a raw number. */
const CountFields: ReadonlySet<string> = new Set(['rawDataPointRows', 'rawDataPointWarnRows']);

/** Fields that are lists of FULL sentences: one per line, not comma-separated (a comma inside a sentence confuses the boundaries). */
const SentenceListFields: ReadonlySet<string> = new Set(['limitations']);

/** ✎ PSS-L6b: edge-partition warning fields — a separate note, not list rows. */
const EdgeFields: ReadonlySet<string> = new Set(['edgeWarning', 'edgeRowsFirst', 'edgeRowsLast', 'edgeWarningError']);

function fieldLabel(key: string): string {
  const translationKey = FieldLabelKeys[key];

  return translationKey === undefined ? key : t(translationKey);
}

/**
 * Human name of a health check (`U-14`).
 *
 * ⛔ Checks are registered under the names `db`, `jobs`, `sources` (`Program.cs`), and
 * exactly those stood as card headings — an internal identifier above a sentence
 * written for a human. The same class as #437/#438/#440/#441: server values
 * are not interface text and are not translated (`D-95`).
 *
 * ⛔ The fallback is the IDENTIFIER ITSELF, not `⟦health.check.…⟧`: the set
 * of checks is defined by the server (`AddCheck<…>`), and a fourth check will appear in the
 * report before the row for it in `09-seed.sql`. A marked key in place
 * of a clear `smtp` would be a degradation, not a signal — the same argument
 * as in `permissionLabel.ts`.
 */
export function checkLabel(name: string): string {
  const key = `health.check.${name}`;

  return hasText(key) ? t(key) : name;
}

/**
 * Marker «a value exists, and it is empty» (UI pass, F7).
 *
 * ⛔ An empty cell reads TWO ways: «there are no missing filegroups» and «this
 * row failed to load». This is the same class as `A7-04` above on this same
 * page, only one row smaller: empty ≠ error must be
 * visible, not guessed (`FR-14.22`).
 *
 * ⚠ A dash, not `t('…')`: strings of this application come from the server catalog
 * (`09-seed.sql`), there is no key for «none» there, and a bare `t()` without a string would show
 * `⟦…⟧` — i.e. would replace one unclear cell with another. The same
 * argument as in `passwordToggleProps` (`pages/LoginPage.tsx`). The marker is
 * language-neutral, so replacing it with a catalog string later rebuilds nothing
 * here.
 */
const EmptyValue = '—';

/**
 * Value of a `/health/db` field in a form suitable for a cell.
 *
 * ⛔ A raw `String(value)` was the defect: `missingFilegroups` and `limitations`
 * are LISTS (`DatabaseHealthCheck.cs`, `data["missingFilegroups"] = missing`),
 * and `String([])` is an empty string. A healthy system (no missing group,
 * no mode limitation) drew two empty rows among eight
 * filled ones. A non-empty list it glued together without spaces (`A,B`).
 */
function fieldValue(value: unknown): string {
  if (Array.isArray(value)) {
    return value.length === 0 ? EmptyValue : value.map(String).join(', ');
  }

  if (value === null || value === undefined) return EmptyValue;

  const text = String(value);

  return text.trim().length === 0 ? EmptyValue : text;
}

/**
 * Field value for a database panel cell: what `fieldValue` gives, but counters
 * are formatted, and a list of sentences (`limitations`) — one sentence per line.
 * An empty list still gives `—` (via `fieldValue`).
 */
function displayValue(key: string, value: unknown): ReactNode {
  if (CountFields.has(key) && typeof value === 'number') return formatNumber(value);

  if (SentenceListFields.has(key) && Array.isArray(value) && value.length > 0) {
    return (
      <ul className="ecr-health-sentences" data-health-sentences="">
        {value.map((sentence, index) => (
          <li key={`${String(index)}:${String(sentence)}`}>{String(sentence)}</li>
        ))}
      </ul>
    );
  }

  return fieldValue(value);
}

/*
 * ✎ `badgeColor(status)` stood here — this page's own trio of colors.
 * Its decision is not lost: «three states, not two; `Degraded` is not an error,
 * the system works but something is missing in it, and red would teach the operator not to
 * look at red» — it was moved to `statusTable.health`
 * (`shared/ui/StatusBadge.tsx`) together with the explanation itself. The difference is that
 * now it is ONE per application, not the fifth of five copies, which had already managed to
 * diverge between pages.
 */
