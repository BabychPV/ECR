import { Suspense, useId, useState, type JSX } from 'react';
import { Badge, Box, Button, Group, Modal, ScrollArea, Stack, Table, Text, Textarea, UnstyledButton, VisuallyHidden } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { PeriodCalendarDto, ReopenPeriodRequest } from '@/api/types';
import { CollapsibleNote, noteStorageKey, readNoteCollapsed, writeNoteCollapsed } from '@/features/common/CollapsibleNote';
import { hasProjectGrant } from '@/features/documents/projectGrant';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Hint } from '@/shared/ui/Hint';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { formatMonthYear, formatPeriodKey } from '@/shared/format';
import { siteMomentText, siteUntilText, zoneClock } from '@/shared/siteMoment';
import { showApiError, showDone } from '@/shared/ui/notify';
import { ProjectRecalcBannerSlot } from '@/features/recalc/ProjectRecalcBannerSlot';
import { t } from '@/shared/i18n';
import { projectsQuery } from '@/features/projects/allProjects';
import { effectivePeriodState } from '@/features/projects/periodEffective';
import { PeriodReopenedDocuments, reopenedSummaryText } from '@/features/projects/PeriodReopenedDocuments';
import {
  getProjectDocumentReopens,
  projectDocumentReopensKey,
  type ProjectDocumentReopenItem,
} from '@/features/documents/periodReopen/api';
import { lazyPart } from '@/shared/ui/lazyPart';

// The site time zone rule lives in `shared/siteMoment`; the name stays available from here.
export { siteMomentText } from '@/shared/siteMoment';

// UI-33: year tiles and "All projects" — a separate chunk (budget `D-132`).
const PeriodYearTiles = lazyPart(async () => ({
  default: (await import('@/features/projects/PeriodsOverview')).PeriodYearTiles,
}));
// ✎ UAT-p3: the person looked for recalculation right here — the same action as on the document list (a separate chunk, D-132).
const ProjectRecalculateAction = lazyPart(async () => ({
  default: (await import('@/features/documents/ProjectRecalculateAction')).ProjectRecalculateAction,
}));
/**
 * The date field is behind `import()`, and not for style.
 *
 * ⛔ `@mantine/dates` pulls in `dayjs`, and with a STATIC import it already
 * broke the `D-132` gate on `SnapshotsPage` (259.3 KB gzip against the 250 limit). The field
 * appears only in the reopen dialog — that is, in an action one
 * administrator performs a few times a year; there is no reason to load `dayjs` for everyone who just
 * looks at the period calendar.
 */
const DateInput = lazyPart(async () => {
  const module = await import('@/shared/dates/DateInputWithStyles');

  return { default: module.DateInput };
});

/** Zone offset from UTC in milliseconds at EXACTLY this moment (daylight saving time is also a moment). */
function zoneOffsetMs(instant: number, timeZoneId: string): number {
  const parts = zoneClock(timeZoneId).formatToParts(new Date(instant));

  const at = (type: Intl.DateTimeFormatPartTypes): number =>
    Number(parts.find((part) => part.type === type)?.value ?? '0');

  // ⚠ `% 24`: with `h24` midnight arrives as "24", and without this the day would slip
  // exactly at the boundary for which the whole function exists.
  const wall = Date.UTC(at('year'), at('month') - 1, at('day'), at('hour') % 24, at('minute'), at('second'));

  return wall - instant;
}

function SiteTime({
  value,
  zone,
  dateOnly = false,
  inclusiveEnd = false,
}: {
  readonly value: string | null | undefined;
  readonly zone: string;
  readonly dateOnly?: boolean;
  /**
   * The boundary is EXCLUSIVE (`endsAt` — "closed after this moment"), but what must be shown
   * is the last DAY when it is still possible: midnight of 17 March is "until 16
   * March inclusive", not "17 March".
   */
  readonly inclusiveEnd?: boolean;
}): JSX.Element {
  if (value === null || value === undefined || value === '') return <span data-timestamp="none">—</span>;

  const text = siteMomentText(value, zone, dateOnly, inclusiveEnd);
  if (text === null) return <span data-timestamp="unparsed">{value}</span>;

  return (
    <time dateTime={value} title={value} data-timestamp="ok">
      {text}
    </time>
  );
}

/**
 * Which calendar span the period covers (`X-34`): "January 2026",
 * «Q4 2025», «2026».
 *
 * ⛔ `Sequence` is an ordinal number, not a month (`R-A6`): in a quarterly
 * project 202504 is the fourth QUARTER of 2025, not April. A label without
 * the project's periodicity would guess a month.
 */
export function periodCaption(year: number, sequence: number, kind: string): string {
  if (kind === 'Monthly' && sequence >= 1 && sequence <= 12) {
    // ⚠ `A2-10`: the month comes from the catalog, not from `Intl` (Chrome has no `kk`).
    return formatMonthYear(year, sequence);
  }

  if (kind === 'Quarterly') return t('periods.quarterOf', { quarter: sequence, year });
  if (kind === 'Yearly') return String(year);

  return t('periods.customOf', { sequence, year });
}

/**
 * ✎ Period clarity (human 07.11, item a): the moment from which a month is locked — one date in the row.
 *
 * ⚠ A reopened and not yet closed month is locked by the reopen deadline (`D-68`), not by the
 * calendar: otherwise the row would show a past date above an open month.
 */
export function lockMomentOf(period: {
  readonly state: string;
  readonly endsAt: string;
  readonly reopenedUntil?: string | null;
}): string {
  const reopened = period.reopenedUntil ?? null;

  return reopened !== null && period.state !== 'Closed' ? reopened : period.endsAt;
}

/**
 * The chosen CALENDAR date → the moment until which the period stays open.
 *
 * ⛔ The boundary is midnight of the NEXT day in the SITE time zone, i.e. literally the same
 * as the server computes for an empty `until` (`ReopenPeriodHandler.EndOfSiteDay`,
 * `local.Date.AddDays(1)` → UTC, `D-68`). The two other obvious options are
 * wrong:
 *  - `date.toISOString()` gives MIDNIGHT AT THE START of the chosen day, i.e. the window is
 *    a day shorter: "open until 30 September" would close on the evening of the 29th;
 *  - midnight in the time zone of WHOEVER IS LOOKING differs from the site zone by exactly
 *    the offset difference — for a project in `Asia/Atyrau` (+05:00) opened from
 *    Kyiv (+02:00/+03:00) that is 2–3 hours exactly where "made it or not" is decided
 *    (the same defect the time zone label above the table warns about).
 *
 * ⚠ Two approximations, not one: the offset depends on the moment, and the moment on
 * the offset. The first approximation measures the offset on this side of the daylight saving transition, the second
 * — on that side; for zones without a transition both give the same.
 */
export function endOfSiteDayUtc(day: Date, timeZoneId: string): string {
  const wall = Date.UTC(day.getFullYear(), day.getMonth(), day.getDate() + 1);
  const first = wall - zoneOffsetMs(wall, timeZoneId);

  return new Date(wall - zoneOffsetMs(first, timeZoneId)).toISOString();
}

/**
 * Projects and the calendar of their periods.
 *
 * ⚠ Period state is **computed from time and offsets**, not stored as a field:
 * a stored status would diverge from the calendar exactly when a background job
 * failed. So the screen shows what the server returns and does not compute itself.
 *
 * ⚠ `PeriodKey = Year*100 + Sequence` (R-A6), and `Sequence` is the **ordinal
 * number of the period**, not a month: a quarterly project has four.
 *
 * ✎ Period clarity (human 07.11): the page is ONLY month locking (state, lock date, reopening).
 * Project lifecycle (create, clone, activate, archive), route, policies and time zone — in
 * project settings (`ProjectSettingsPage`), recalculation — on the document list.
 */
export function PeriodsPage({ projectId }: { readonly projectId: number }): JSX.Element {
  // UI-33: the period chosen by a year tile — its calendar row is highlighted.
  const [tileKey, setTileKey] = useState<number | null>(null);
  const queryClient = useQueryClient();
  const session = useSession();

  // ✎ Periods dedup (human 27.11): the month table is in a collapsed "Details" (closed by default), the choice
  // is remembered per person with the same `ecr.note.*` key as collapsing of explanations (`CollapsibleNote`).
  const detailsKey = noteStorageKey('periods-details', session.data?.userId);
  const [detailsChosen, setDetailsChosen] = useState<{ key: string; open: boolean } | null>(null);
  const detailsOpen = detailsChosen?.key === detailsKey ? detailsChosen.open : readNoteCollapsed(detailsKey) === false;
  const detailsBodyId = useId();
  const toggleDetails = (): void => {
    writeNoteCollapsed(detailsKey, detailsOpen);
    setDetailsChosen({ key: detailsKey, open: !detailsOpen });
  };

  // Which period we are reopening; `null` — the dialog is closed.
  const [reopening, setReopening] = useState<number | null>(null);

  // Reason and reopen deadline. Both are reset WHEN THE DIALOG OPENS
  // (`openReopen` below), not when it closes: the reason of a previous opening
  // left in the field is the quietest way to sign this action with an explanation from
  // a completely different period (the same choice as in `ReasonModal`).
  const [reopenReason, setReopenReason] = useState('');
  const [reopenUntil, setReopenUntil] = useState<Date | null>(null);

  // ⛔ Projects are SELECTED from a list, not typed in by number. This is not about
  // convenience: without the list the project STATE is not visible, and it determines whether
  // periods open at all (`A7-25`).
  // ⛔ `X-07`: all pages, not the first 200 silently (`projectsQuery` = `fetchAllProjects` under a single key).
  const projects = useQuery({ ...projectsQuery });

  const periods = useQuery({
    queryKey: ['periods', projectId],
    queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(projectId)}/periods`),
  });

  // ✎ Acceptance i4: closed months, open for individual documents, — "Locked · N document(s) reopened until …".
  // A list error does not hide the calendar: rows just stay "Locked".
  const documentReopens = useQuery({
    queryKey: projectDocumentReopensKey(projectId),
    queryFn: () => getProjectDocumentReopens(projectId),
  });
  /** Active exceptions of one month — for the calendar row and the year tile (one source). */
  const reopensOf = (periodKey: number): ProjectDocumentReopenItem[] =>
    (documentReopens.data?.items ?? []).filter((item) => item.periodKey === periodKey);

  // ✎ Projects (mockup 08.11): the project comes from the tab address (`/projects/:id/periods`); there is no project choice here anymore
  // (the former auto-selection of the only project `U-10` and the "All projects" overview — now the `/projects` list).
  const selected = (projects.data?.items ?? []).find((p) => p.id === projectId);

  /** Re-reads projects and the calendar after any change. */
  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
    await queryClient.invalidateQueries({ queryKey: ['periods', projectId] });
  };

  /**
   * Reopening a closed period (`FR-1.10`).
   *
   * ⛔ Reopening a period and reopening a document are DIFFERENT operations with different
   * rights (`D-67`). The `Period.Reopen` right existed since Stage 3, but there was no button:
   * a closed period could not be reopened from the interface at all, and neither could a document in
   * it — because returning a sheet is rejected with `ECR-PRD-4223` while the
   * period is closed.
   */
  const reopenPeriod = useMutation({
    mutationFn: (target: { id: number; reason: string; until: string | null }) =>
      apiFetch(`/api/v1/periods/${target.id}/reopen`, {
        method: 'POST',
        body: JSON.stringify({
          reason: target.reason,

          /*
           * ⛔ A hard-coded `until: null` stood here with the comment "Indefinitely"
           * — a promise the server NEVER keeps. With an empty `until`
           * `ReopenPeriodHandler` takes `EndOfSiteDay` (`D-68`), i.e. the period
           * closes itself at midnight in the site time zone; an indefinite
           * reopening does not exist in principle. A person clicked "reopen",
           * read "indefinitely" and learned about the boundary after the fact —
           * the next morning, when the period was closed again.
           *
           * ⚠ Now `null` stays a VALUE, not a default that
           * is kept quiet about: an empty deadline field means exactly what the server will do,
           * and the label under the field says so in words.
           */
          until: target.until,
        } satisfies ReopenPeriodRequest),
      }),
    onSuccess: async () => {
      await refresh();
      setReopening(null);
      showDone(t('periods.reopened'));
    },
    onError: showApiError,
  });

  /*
   * ⚠ The SITE time zone, not the one the administrator sits in: the reopening
   * deadline is a moment, and the server measures it by exactly this zone (`D-68`).
   *
   * ⚠ `?? 'UTC'` — a branch that does not occur in practice: the dialog opens only from
   * a calendar row, i.e. `periods.data` has already arrived by then. It is named
   * because a silent fallback zone would be the quietest of all possible
   * untruths about the deadline.
   */
  const siteZone = periods.data?.timeZoneId ?? 'UTC';

  // UI-33: the date of tiles and overview — by the same time zone rule as the calendar columns.
  // ✎ UAT 08.11 (e2): display moment for the effective state of months.
  const nowMs = Date.now();

  const siteDate = (value: string, zone: string, inclusiveEnd: boolean): string | null =>
    siteMomentText(value, zone, true, inclusiveEnd);

  // What goes into the request body. `null` — an empty field, i.e. "until the end of the
  // site day" by the SERVER's decision, not ours.
  const reopenUntilIso = reopenUntil === null ? null : endOfSiteDayUtc(reopenUntil, siteZone);

  /*
   * ⛔ A deadline that has already passed is not sent to the server. The domain does NOT reject it —
   * `Period.Reopen` takes any moment — and the consequence is worse than a refusal:
   * the period goes into `Grace` with a boundary in the past, so the nearest run of
   * `PeriodStateJob` would close it back, and on screen this would look like
   * "the button did not work".
   *
   * ⚠ The boundary is compared with a MOMENT, not a calendar date: the chosen TODAY's
   * date gives the end of today's site day — it is still ahead, and
   * there is no reason to forbid it.
   */
  const reopenUntilPast = reopenUntilIso !== null && Date.parse(reopenUntilIso) <= Date.now();

  const openReopen = (periodId: number): void => {
    setReopenReason('');
    setReopenUntil(null);
    setReopening(periodId);
  };

  // ⛔ The `Period.Reopen` right does not say WHOSE periods: the server also requires a Manage
  // grant on the project (`ReopenPeriodHandler`). Without this condition the button would promise
  // an action that ends in a 403.
  const reopeningPeriod = periods.data?.periods.find((period) => period.id === reopening);

  const reopens = can(session.data, 'Period.Reopen') && hasProjectGrant(session.data, projectId, 'Manage');

  return (
    <>
      {/* ✎ UAT recalc-progress (a2) + Projects 08.11 (f4): recalculation progress — on the project's Periods tab. */}
      <ProjectRecalcBannerSlot projectId={projectId} />

      {/* ✎ Projects (mockup 08.11, row f4): above the calendar — the year heading and "Recalculate project…" (only Active and
          `Calculation.Recalculate`, the same component and skipped list as on the document list). */}
      <Group justify="space-between" align="flex-start" mb="xs" wrap="wrap" gap="sm">
        <CollapsibleNote noteId="periods-lock-only" summary={t('periods.lockOnlyNote')}>
          {t('projects.periods.legend')}
        </CollapsibleNote>
        {selected !== undefined && selected.status === 'Active' && can(session.data, 'Calculation.Recalculate') && (
          <Suspense fallback={null}>
            <ProjectRecalculateAction key={selected.id} project={selected} label={t('periods.recalcProject')} />
          </Suspense>
        )}
      </Group>

      {selected?.status === 'Draft' && (
        <Text c="statusWarning" size="sm" mb="xs">
          {t('periods.draftHint')}
        </Text>
      )}

      <AsyncBoundary<PeriodCalendarDto>
        isPending={periods.isPending}
        error={periods.error}
        data={periods.data}
        isEmpty={(calendar) => calendar.periods.length === 0}
        emptyTitle={t('periods.noPeriods')}
        emptyHint={t('periods.noPeriodsHint')}
        skeleton="table"
        onRetry={() => void periods.refetch()}
      >
        {(calendar) => (
        <>
        {/* ⛔ The time zone is named NEXT TO the boundaries, not only in the creation form
            (directive PK-1 no. 06 §3). The columns below show moments in the SITE
            time zone (`D-68`), and without a label "01.02 00:00" reads as the
            local time of whoever is looking. For a project in `Asia/Atyrau`
            (+05:00), opened from Kyiv (+02:00/+03:00), that is a 2–3
            hour difference exactly where "made it or not" is decided. */}
        <Suspense fallback={null}>
          <PeriodYearTiles
            calendar={calendar}
            projectCode={selected?.code ?? ''}
            projectStatus={selected?.status}
            siteDate={siteDate}
            reopenedNote={(periodKey) => reopenedSummaryText(reopensOf(periodKey), calendar.timeZoneId)}
            selectedKey={tileKey}
            // ✎ Reopen on the tile too: the same `openReopen` (dialog) and the same `reopens` condition as in the table.
            onReopen={reopens ? openReopen : undefined}
            reopenCaption={(period) => periodCaption(period.year, period.sequence, calendar.periodKind)}
            onPick={(key) => {
              setTileKey(key);
              // The table row is in "Details": the tile expands it (without saving the choice — it is not the person's choice) and leads to the row.
              setDetailsChosen({ key: detailsKey, open: true });
              window.setTimeout(
                () => document.querySelector(`[data-period-row="${String(key)}"]`)?.scrollIntoView?.({ block: 'nearest' }),
                0,
              );
            }}
          />
        </Suspense>

        <Text size="xs" c="dimmed" mb="xs">
          {t('periods.timeZone')}: {calendar.timeZoneId}
        </Text>

        {/* ⛔ Audit pass 5: without limiting the container width, the state `Badge` labels
            (`Table.Th periods.state`) were cut off with an ellipsis as soon as the
            page narrowed (Mantine `Badge .label` — `overflow:hidden;
            text-overflow:ellipsis`) — the same defect already fixed
            for the role matrix in `SecurityPage.tsx`, with the same technique. */}
        {/* ✎ Period clarity (human 07.11, item a): the page is ONLY month locking. Row = month: label,
            state (Open / Late (flagged) / Locked) and ONE date "Locks on"; key and ordinal number — in the hint.
            The "Range" columns (start — hard close, which read as "the month lasts until the 15th of the next") and
            "Grace until" were removed: late edits are marked as before (`D-70`), they are visible from the row state. */}
        <Box className="ecr-note" data-note="periods-details" data-collapsed={detailsOpen ? 'false' : 'true'} mb="xs">
          <UnstyledButton
            className="ecr-note-toggle"
            aria-expanded={detailsOpen}
            aria-controls={detailsBodyId}
            onClick={toggleDetails}
            title={detailsOpen ? t('common.noteCollapse') : t('common.noteExpand')}
          >
            <span aria-hidden="true" className="ecr-note-chevron">
              {detailsOpen ? '▾' : '▸'}
            </span>
            <Text span size="sm" fw={500} className="ecr-note-summary">
              {t('periods.details')}
            </Text>
          </UnstyledButton>
        </Box>
        <div id={detailsBodyId} hidden={!detailsOpen}>
        <ScrollArea type="auto" offsetScrollbars>
        <Table striped className="ecr-sticky-head" data-periods-table="months">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('periods.columnMonth')}</Table.Th>
              <Table.Th>{t('periods.state')}</Table.Th>
              {/* ⚠ `Hint` with `focusable` (Q-337): the formula uses the REAL numbers of the project policy, keyboard accessible. */}
              <Table.Th>
                <Hint
                  focusable
                  label={t('periods.locksOnHint', {
                    grace: calendar.policy.graceOffsetDays,
                    hardClose: calendar.policy.hardCloseOffsetDays,
                    code: calendar.policy.code,
                  })}
                >
                  <Text span td="underline dotted" fw={600} size="sm">
                    {t('periods.locksOn')}
                  </Text>
                </Hint>
              </Table.Th>
              {/* ⚠ `X-29`: the actions column has a screen-reader name, not empty. */}
              <Table.Th>
                <VisuallyHidden>{t('common.actions')}</VisuallyHidden>
              </Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {calendar.periods.map((period) => (
              <Table.Tr
                key={period.periodKey}
                data-period-row={period.periodKey}
                data-selected={tileKey === period.periodKey ? 'true' : undefined}
                {...(tileKey === period.periodKey ? { bg: 'var(--mantine-primary-color-light)' } : {})}
              >
                <Table.Td>
                  {/* ⚠ `X-34`: what exactly the period covers — by the project's
                      periodicity, not by `periodKey` arithmetic (`R-A6`).
                      ✎ Period clarity: the label is the main thing, key and number — in the hint (focus/hover). */}
                  <Hint
                    focusable
                    label={t('periods.keyTooltip', { key: period.periodKey, sequence: period.sequence })}
                  >
                    <Text span fw={600} size="sm" data-period-caption="" data-period-key={period.periodKey}>
                      {periodCaption(period.year, period.sequence, calendar.periodKind)}
                    </Text>
                  </Hint>
                  {period.isCurrent && (
                    <Badge ml="xs" size="xs" variant="light">
                      {t('periods.current')}
                    </Badge>
                  )}
                  {/* ⛔ UI audit, lane 2: `CurrentPeriod` is an interface
                      hint, NOT an access rule (`D-77`); "Pin"
                      allows making any period current regardless
                      of its state. The consequence without this badge — "current"
                      silently ended up on a Closed period, while the one that
                      was really Open stayed with no mark at all, and
                      nothing on screen signaled it. */}
                  {period.isCurrent && period.state !== 'Open' && (
                    <Badge ml="xs" size="xs" color="statusWarning" variant="outline">
                      {t('periods.currentNotOpen')}
                    </Badge>
                  )}
                </Table.Td>
                <Table.Td>
                  {/* ⛔ UI audit, lane 8 (the decision is NOT revoked, only moved):
                      `ScrollArea` (Audit pass 5) wraps the TABLE, but the
                      `Badge` itself was still able to shrink — table-layout: auto
                      takes the column width from what is RENDERED, and
                      `.mantine-Badge-label`'s own `overflow:hidden`
                      lets it "fit" into any width instead of
                      forcing the table (and with it ScrollArea)
                      to scroll. The result — "Scheduled" became
                      an unreadable "S…". `min-width: fit-content` is now carried
                      by `StatusBadge` ITSELF — unconditionally, for all variants:
                      a page that has to remember this prop is the same
                      discrepancy between screens that the set
                      was created to eliminate (the same defect was already caught separately for
                      `SnapshotsPage`). */}
                  {/* ✎ UAT 08.11 (e2/e3): the EFFECTIVE state — the same as in the grid: a passed lock boundary = Locked. */}
                  {/* ✎ debt-1109 i4-P3: a closed month with exceptions — the row "Locked · 1 document reopened until …" already
                      says "Locked"; a separate badge above it duplicated the word. The state attribute stays for guards and e2e. */}
                  <span data-period-state={effectivePeriodState(period, nowMs)}>
                    {!(effectivePeriodState(period, nowMs) === 'Closed' && reopensOf(period.periodKey).length > 0) && (
                      <StatusBadge kind="period" state={effectivePeriodState(period, nowMs)} />
                    )}
                  </span>
                  {effectivePeriodState(period, nowMs) === 'Closed' && (
                    <PeriodReopenedDocuments
                      projectId={projectId}
                      periodKey={period.periodKey}
                      periodCaption={periodCaption(period.year, period.sequence, calendar.periodKind)}
                      timeZoneId={calendar.timeZoneId}
                      items={reopensOf(period.periodKey)}
                      canClose={documentReopens.data?.canClose === true}
                    />
                  )}
                  {/* ⚠ A period open beyond the calendar is shown separately: otherwise
                      `Open` after the end of the month looks like a calendar
                      malfunction, not like a deliberate decision of a person. */}
                  {period.reopenedUntil !== null && effectivePeriodState(period, nowMs) !== 'Closed' && (
                    <Badge ml="xs" size="xs" color="statusWarning" variant="outline">
                      {/* ⚠ Here `formatDateTime`, not `<Timestamp>`: the moment
                          is substituted INSIDE a catalog string, and the component
                          is a node that cannot be nested into a `t()` parameter. The hour
                          stays (unlike the period boundaries above): this is the
                          FINAL DEADLINE, and "until 30 September" without an hour does not
                          answer the question "can I still make it today". */}
                      {t('periods.reopenedUntil', {
                        until:
                          siteUntilText(period.reopenedUntil, calendar.timeZoneId) ?? period.reopenedUntil,
                      })}
                    </Badge>
                  )}
                </Table.Td>
                {/* ✎ Period clarity: ONE date — when the month locks. A reopened month locks by the
                    reopen deadline (`D-68`), the rest — by the hard close (`endsAt`, exclusive boundary: "Locks on" is the moment
                    from which a record is no longer accepted). With the hour: it is a deadline, in the SITE time zone. */}
                <Table.Td data-period-locks-on={period.periodKey}>
                  <SiteTime value={lockMomentOf(period)} zone={calendar.timeZoneId} />
                </Table.Td>
                <Table.Td>
                  <Group gap="xs" justify="flex-end">
                    {effectivePeriodState(period, nowMs) === 'Closed' && reopens && (
                      <Button
                        size="xs"
                        variant="subtle"
                        onClick={() => openReopen(period.id)}
                      >
                        {t('periods.reopen')}
                      </Button>
                    )}
                  </Group>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
        </ScrollArea>
        </div>
        </>
        )}
      </AsyncBoundary>

      {/*
        ⛔ Not `ReasonModal`, and this is not duplication for duplication's sake: reopening
        collects TWO values — a reason and a deadline — while `ReasonModal` accepts exactly
        one field and lives in `shared/ui`, so extending it for a single
        screen would mean paying for it with all its consumers. The reason behavior
        stays the same: the field is required, the button is disabled while it is empty.
      */}
      <Modal
        opened={reopening !== null}
        onClose={() => setReopening(null)}
        // ✎ Live pass 08.11 (P3): the title names the month ("Reopen January 2026?"), not the impersonal "Reopen period".
        title={
          reopeningPeriod === undefined || periods.data === undefined
            ? t('periods.reopen')
            : t('periods.reopenTitle', {
                period: formatPeriodKey(reopeningPeriod.periodKey, periods.data.periodKind),
              })
        }
      >
        <Stack gap="xs">
          <Textarea
            label={t('workflow.reason')}
            description={t('periods.reopenHint')}
            value={reopenReason}
            onChange={(event) => setReopenReason(event.currentTarget.value)}
            minRows={3}
            autosize
            data-autofocus
          />

          {/*
            ⚠ `Suspense` with an empty fallback node: the field ships as a separate chunk, and
            "loading…" for those milliseconds would read as a malfunction. This does not open
            a silent loss of the deadline — an empty field means `null`, i.e.
            exactly what the caption under it promises.

            ⛔ NOT `minDate`: it would silently discard a manually typed past date,
            and the person would see an empty field with no word about why. The boundary
            here is guarded by a visible reason below, not by a vanished value.
          */}
          <Suspense fallback={null}>
            <DateInput
              label={t('periods.reopenUntil')}
              description={t('periods.reopenUntilHint')}
              // The format is set in code — unambiguous and independent of the OS locale.
              clearable
              value={reopenUntil}
              onChange={setReopenUntil}
              /*
               * ⚠ The reason is a dedicated catalog string, not a borrowed state
               * label. Until then `periods.reopenedUntil` ("open until
               * {until}") stood here, since there was no string of its own; it reads as "the period
               * is open until…", although the period has NOT been reopened yet — i.e. it describes
               * the consequence instead of the reason for the refusal.
               *
               * ⛔ The guard itself does not duplicate the server: `Period.Reopen` accepts a past
               * deadline, and the period would go into `Grace` with a boundary in the past,
               * and the next run of `PeriodStateJob` would close it — silently.
               */
              error={reopenUntilPast ? t('periods.reopenUntilPast') : undefined}
            />
          </Suspense>

          <Group justify="flex-end" mt="md">
            <Button variant="default" onClick={() => setReopening(null)}>
              {t('common.cancel')}
            </Button>
            <Button
              disabled={reopenReason.trim().length === 0 || reopenUntilPast}
              loading={reopenPeriod.isPending}
              onClick={() => {
                if (reopening !== null) {
                  reopenPeriod.mutate({
                    id: reopening,
                    reason: reopenReason.trim(),
                    until: reopenUntilIso,
                  });
                }
              }}
            >
              {t('periods.reopen')}
            </Button>
          </Group>
        </Stack>
      </Modal>
    </>
  );
}

/*
 * ✎ `stateColor(state)` stood here. Its substantive decision — "`Grace` is highlighted
 * with a separate color and not collapsed into "open": an edit in the grace period
 * is marked as late (D-70) and looks different in the audit" — lives on in
 * `statusTable.period` (`shared/ui/StatusBadge.tsx`), where `Grace` is `warning`.
 *
 * ⛔ But what the set deliberately does NOT have is `default: 'blue'`, which `Scheduled`
 * fell into here: "not yet open" was painted the same color as
 * an unknown server state, i.e. "nothing to do" and "the client is behind the
 * server" were indistinguishable on screen. In the set `Scheduled` is `muted`,
 * unknown is `warning`.
 */
