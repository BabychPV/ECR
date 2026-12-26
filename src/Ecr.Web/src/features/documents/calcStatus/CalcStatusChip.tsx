import { useId, useState, type JSX } from 'react';
import { Badge, Button, Group, Popover, Stack, Text, VisuallyHidden } from '@mantine/core';
import { formatDate, formatDateTime, formatTime } from '@/shared/format/datetime';
import { formatMonthName } from '@/shared/format';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { DisabledReason } from '@/features/common/DisabledReason';
import { useDrawnTables } from '@/features/grid/drawnTables';
import { requestIssuesTab } from '../notices/useOpenStatus';
import {
  calcStatusOf,
  NoPreviousMonths,
  previousMonthsAfter,
  previousShown,
  type ApprovedCause,
  type CalcStatusView,
  type CardStaleness,
  type JobOrigin,
  type LocalRecalc,
  type LockedReason,
  type PreviousShown,
} from './calcStatusModel';
import { useShownOwnRecalculation } from './ownRecalculation';
import { useCalcStatusAnswer } from './useDocumentCalcStatus';

export { CalcStatusPollMs } from './useDocumentCalcStatus';

interface CalcStatusChipProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Fallback from the card (before the `calc-status` response). */
  readonly card: CardStaleness;
  readonly local: LocalRecalc;
  /** «Recalculate» / «Retry» — the same action as in «More» and F9; `null` — the role does not have it. */
  readonly recalculate: { readonly run: () => void; readonly loading: boolean; readonly blockedReason: string | null } | null;
  /**
   * ✎ DOCUX (live pass 27.11): the messages row has calculation problems (rows not calculated, formula errors). The run
   * FINISHED, but not cleanly: the chip «Calculated with issues» (warning tone) instead of «✓ Calculated» — and the row and the chip say
   * the same thing.
   */
  readonly issues?: boolean;
  /**
   * ✎ submitted-months AC-4: the list of calculation problems is still loading — «✓ Calculated» would be untrue (there may be
   * problems), so the «up to date» chip stays silent until the response arrives. The states «stale / queued / error» are truthful without it.
   */
  readonly issuesPending?: boolean;
  /**
   * ✎ recalc-window (human's decision 12.12): a draft of an active sheet was recalculated in a month closed for input — the chip's
   * help line (the same fact as the mark near the banner; document card, `sheets[].recalculatedAfterInputClosed`).
   */
  readonly recalculatedAfterInputClosed?: boolean;
  /** ✎ doc-header-redesign (mockup v5): label of the fact before the chip («Last calculation:»); no chip — no label either. */
  readonly label?: string;
  /** ✎ doc-head-a2: an up-to-date calculation without problems — no chip (the header stays silent about the ordinary). */
  readonly quiet?: boolean;
}

const short = (periodKey: number): string => formatMonthName(periodKey % 100).slice(0, 3);

/** Help about stale months that cannot be recalculated (Q3) — keys as literals. */
function lockedNote(reason: LockedReason, months: string): string {
  switch (reason) {
    case 'approved':
      return t('calcStatus.approvedMonths', { months });
    case 'notOpen':
      return t('calcStatus.notOpenMonths', { months });
    case 'archived':
      return t('calcStatus.archivedMonths', { months });
    case 'closed':
      // ✎ recalc-window (human's decision 12.12): a closed month is «not recalculated» only OUTSIDE the project window.
      return t('calcStatus.windowClosedMonths', { months });
  }
}

interface LockedNote {
  readonly id: 'locked' | 'owed';
  readonly text: string;
  /** What to do about it; the row of the status is one line, so the words are in the hint. */
  readonly hint: string | undefined;
}

/** F12: approved months by what has changed since; months with the same cause are one note. Without a cause — the general words. */
function approvedNotes(view: CalcStatusView): LockedNote[] {
  const byCause = new Map<string, { readonly cause: ApprovedCause | null; readonly months: string[] }>();
  for (const month of view.lockedMonths) {
    if (month.reason !== 'approved') continue;
    const { cause } = month;
    const key = JSON.stringify(cause && [cause.dataChanged, cause.versionCount, cause.versions.map((v) => [v.methodologyId, v.approvedVersion, v.version])]);
    const known = byCause.get(key) ?? { cause, months: [] };
    known.months.push(short(month.periodKey));
    byCause.set(key, known);
  }
  return [...byCause.values()].map(({ cause, months: list }) => {
    const months = list.join(', ');
    if (cause === null) return { id: 'locked', text: lockedNote('approved', months), hint: t('calcStatus.approvedMonthsHint') };
    const more = cause.versionCount - cause.versions.length;
    const lines = [
      ...cause.versions.map((v) => {
        const said = { name: localized(v.nameL10n) || v.code, from: v.approvedVersion ?? '', to: v.version, date: formatDate(v.publishedAt) };
        return v.approvedVersion === null ? t('calcStatus.approvedVersionFirst', { name: said.name, to: said.to, date: said.date }) : t('calcStatus.approvedVersion', said);
      }),
      ...(more > 0 ? [t('calcStatus.approvedVersionsMore', { count: more })] : []),
      t('calcStatus.approvedMonthsNext'),
    ];
    const text =
      cause.versionCount === 0
        ? t('calcStatus.approvedMonthsData', { months })
        : cause.dataChanged
          ? t('calcStatus.approvedMonthsBoth', { months })
          : t('calcStatus.approvedMonthsVersions', { months });
    return { id: 'locked', text, hint: lines.join('\n') };
  });
}

function notesOf(view: CalcStatusView): LockedNote[] {
  const reasons: LockedReason[] = ['closed', 'notOpen', 'approved', 'archived'];
  return reasons.flatMap((reason) => {
    if (reason === 'approved') return approvedNotes(view);
    const months = view.lockedMonths.filter((month) => month.reason === reason).map((month) => short(month.periodKey));
    return months.length === 0 ? [] : [{ id: 'locked' as const, text: lockedNote(reason, months.join(', ')), hint: undefined }];
  });
}

/** Who set the task: «automatic», «after a source change», «scheduled», «started by X»; `null` — own or unknown. */
function originText(origin: JobOrigin | null): string | null {
  if (origin === null) return null;
  if (origin.kind === 'auto') return t('calcStatus.kind.auto');
  if (origin.kind === 'cascade') return t('calcStatus.kind.cascade');
  if (origin.kind === 'scheduled') return t('calcStatus.kind.scheduled');
  if (!origin.own && origin.by !== null) return t('calcStatus.startedBy', { name: origin.by });
  return null;
}

/** Why the previous results are on the screen and what happens next; a year document also names the months. */
function previousText(shown: PreviousShown, year: boolean, active: boolean): string[] {
  return [
    ...(year ? [t('calcStatus.previousMonths', { months: shown.months.map(short).join(', ') })] : []),
    ...(shown.ahead ? [t('calcStatus.previousStateShown')] : []),
    ...(shown.failed ? [t('calcStatus.previousAfterFailure')] : []),
    ...(shown.problem === 'held' ? [t('grid.recalculatedHeld')] : []),
    ...(shown.problem === 'notRead' ? [t('grid.recalculatedNotRead')] : []),
    ...(shown.ahead || shown.failed || shown.problem !== null ? [] : [active ? t('calcStatus.previousUntilRead') : t('calcStatus.previousReading')]),
  ];
}

/**
 * «Previous results shown» must be readable without a click, and the status row is one line of a fixed height: with no room the words
 * before it («Recalculating · Mar (3 of 9)») end with «…» (whole in the popover), and the chip is never narrower than its last words.
 */
const KeepsLastWords = { minWidth: 'min-content', display: 'grid', gridTemplateColumns: 'minmax(1.2em, max-content) max-content' } as const;

const suffix = (words: string | null): string => (words === null ? '' : ` · ${words}`);

/**
 * ✎ DOCUX L4 (§3.2 of the plan; human's decisions Q2, Q3, Q5): ONE calculation chip in the status row — «Calculated 14:02» /
 * «Results out of date · Recalculate» / «Queued · position 3» / «Recalculating · Mar (3 of 9) · automatic» /
 * «Recalculation failed · Retry» (code and correlation for support — in ⓘ). Closed / approved / unopened stale
 * months — a grey help note next to it, not a warning.
 *
 * State — from the server (`calc-status`): survives a reload, shows own and others' tasks, quiet auto-recalculation (Q2).
 */
export function CalcStatusChip({
  documentId,
  periodKey,
  card,
  local,
  recalculate,
  issues = false,
  issuesPending = false,
  recalculatedAfterInputClosed = false,
  label: heading,
  quiet = false,
}: CalcStatusChipProps): JSX.Element | null {
  const { data: server, receivedAt } = useCalcStatusAnswer(documentId, periodKey, local.queued || local.running);
  useShownOwnRecalculation(documentId, periodKey, local.queued || local.running);
  // Derived state: the months a run has begun are remembered until the tables on the screen are read again, also after the run has ended.
  const [seenMonths, setSeenMonths] = useState(NoPreviousMonths);
  const previousMonths = previousMonthsAfter(seenMonths, documentId, periodKey, server, receivedAt);
  if (previousMonths !== seenMonths) setSeenMonths(previousMonths);
  const shown = previousShown(previousMonths, useDrawnTables());
  // The explanation is the chip description (`aria-describedby`), not part of the name: «Recalculate» remains the name of the action button only.
  const detailId = useId();
  const [hintOpen, setHintOpen] = useState(false);
  const view = calcStatusOf(server, card, local);
  const { status } = view;
  const previousState = shown !== null;

  const notes: readonly LockedNote[] = [
    // F199: beside a failure or old results; alone it is the chip itself.
    ...(view.owed && status.kind !== 'owed' ? [{ id: 'owed' as const, text: t('calcStatus.owed'), hint: t('calcStatus.owedHint') }] : []),
    ...notesOf(view),
    ...(recalculatedAfterInputClosed ? [{ id: 'locked' as const, text: t('calcStatus.recalculatedAfterInputClosed'), hint: undefined }] : []),
  ];
  // The hint is open only while there is one: when it goes (the chip too), it is shut, so a later hint never opens by itself and
  // never takes the focus from the cell.
  const shut = (): null => {
    if (hintOpen) setHintOpen(false);
    return null;
  };
  if (status.kind === 'unknown' && notes.length === 0 && !previousState) return shut();
  if (status.kind === 'upToDate' && issuesPending && !previousState && notes.length === 0) return shut();
  // ✎ doc-head-a2 (mockup A″): «✓ Calculated 10:42» — the ordinary state, not visible in the header; the chip — only when something is wrong.
  if (quiet && status.kind === 'upToDate' && !issues && !previousState && notes.length === 0) return shut();

  // ✎ DOCUX: up to date, but with calculation problems — a warning, not a neutral «✓».
  const withIssues = status.kind === 'upToDate' && issues;
  const tone =
    status.kind === 'failed'
      ? 'danger'
      : status.kind === 'stale' || withIssues
        ? 'warning'
        : status.kind === 'upToDate'
          ? 'neutral'
          : 'info';
  const look = badgeLook(tone);
  const origin = status.kind === 'queued' || status.kind === 'running' || status.kind === 'failed' ? originText(status.origin) : null;
  // Only the chip says it, not a row above the grid: nothing that comes and goes may move the grid. The words take the place of the
  // starter, so the chip stays short in the one-line status row; the starter is in the popover.
  const words = previousState ? t('calcStatus.previousResults') : origin;
  const tail = status.kind === 'unknown' ? (words ?? '') : suffix(words);
  const label = (() => {
    switch (status.kind) {
      case 'upToDate': {
        const time = status.at === null ? '' : formatTime(status.at);
        return `${withIssues ? `⚠ ${t('calcStatus.upToDateIssues', { time })}` : `✓ ${t('calcStatus.upToDate', { time })}`}${tail}`;
      }
      case 'stale':
        return `● ${t('calcStatus.stale')}${tail}`;
      case 'owed':
        return `◷ ${t('calcStatus.owed')}${tail}`;
      case 'queued':
        return `◷ ${status.position === null ? t('calcStatus.queuedNoPosition') : t('calcStatus.queued', { position: status.position })}${tail}`;
      case 'running':
        return `⟳ ${
          status.done === null || status.total === null
            ? t('calcStatus.runningNoStep')
            : t('calcStatus.running', {
                month: status.periodKey === null ? '' : short(status.periodKey),
                done: status.done,
                total: status.total,
              })
        }${tail}`;
      case 'failed':
        return `✕ ${t('calcStatus.failed')}${tail}`;
      case 'unknown':
        return previousState ? tail : null;
    }
  })();
  const hint = (() => {
    switch (status.kind) {
      case 'upToDate':
        return withIssues ? t('calcStatus.issuesHint') : null;
      case 'stale':
        return status.since === null ? t('document.staleResults.hint') : t('document.staleResults.hintSince', { date: formatDateTime(status.since) });
      case 'owed':
        return t('calcStatus.owedHint');
      case 'failed':
        return [t('calcStatus.failedHint'), status.errorCode, status.correlationId].filter((part) => part !== null && part !== '').join(' · ');
      case 'queued':
        // ✎ perf-doc-cold-open (A-14): without the start time (no step median yet) — at least how many tasks are ahead, not a bare
        // «Waiting for other recalculations».
        if (status.estimatedStartAt !== null) return t('calcStatus.queuedEta', { time: formatTime(status.estimatedStartAt) });
        if (status.position === null) return t('calcStatus.queuedHint');
        return status.position <= 1 ? t('calcStatus.queuedNext') : t('calcStatus.queuedAhead', { count: status.position - 1 });
      default:
        return null;
    }
  })();
  const details = [hint, ...(shown === null ? [] : [...previousText(shown, server?.year != null, view.active), origin])].filter((part) => part !== null);
  const detail = details.length === 0 ? null : details.join(' · ');
  if (detail === null) shut();
  const action = status.kind === 'stale' ? t('workflow.recalculate') : status.kind === 'failed' ? t('calcStatus.retry') : null;

  return (
    <Group
      gap="xs"
      wrap="nowrap"
      {...(previousState ? { style: { flexShrink: 1 } } : {})}
      data-testid="calc-status"
      data-calc-status={status.kind}
      data-calc-issues={withIssues || undefined}
      aria-live="polite"
    >
      {heading !== undefined && (
        <Text span size="xs" c="dimmed" className="ecr-fact-label">
          {heading}
        </Text>
      )}
      {label !== null && (
        <Popover position="bottom-start" withArrow shadow="md" width={360} disabled={detail === null} opened={hintOpen} onChange={setHintOpen} trapFocus={withIssues} returnFocus={withIssues}>
          <Popover.Target>
            <Badge
              component="button"
              type="button"
              size="sm"
              variant="transparent"
              radius="xs"
              c={look.text}
              bg={look.bg}
              styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 500, cursor: detail === null ? 'default' : 'pointer', border: `1px solid ${look.border}`, ...(previousState ? { minWidth: 'min-content' } : {}) }, ...(previousState ? { label: KeepsLastWords } : {}) }}
              data-testid="calc-status-chip"
              onClick={() => setHintOpen(detail !== null && !hintOpen)}
              // The words may be hidden for lack of room (`useHeadFit`): the hint says them.
              title={label}
              aria-describedby={detail === null ? undefined : detailId}
            >
              {previousState ? (
                <>
                  <span style={{ overflow: 'hidden', textOverflow: 'ellipsis' }}>{label.slice(0, label.length - tail.length)}</span>
                  <span style={{ whiteSpace: 'pre' }} data-testid="calc-previous-results">
                    {tail}
                  </span>
                </>
              ) : (
                label
              )}
            </Badge>
          </Popover.Target>
          {detail !== null && (
            <Popover.Dropdown>
              <Stack gap="xs">
                <Text size="sm" fw={600}>
                  {label}
                </Text>
                {details.map((part) => (
                  <Text key={part} size="sm">
                    {part}
                  </Text>
                ))}
                {/* F67: the reasons are on the Issues tab; the words that say so have the way there. */}
                {withIssues && (
                  <Button
                    size="xs"
                    variant="default"
                    onClick={() => {
                      setHintOpen(false);
                      requestIssuesTab();
                    }}
                  >
                    {t('document.notices.showIssues')}
                  </Button>
                )}
              </Stack>
            </Popover.Dropdown>
          )}
        </Popover>
      )}
      {detail !== null && <VisuallyHidden id={detailId}>{detail}</VisuallyHidden>}
      {action !== null && recalculate !== null && (
        <DisabledReason reason={recalculate.blockedReason}>
          <Button size="xs" variant="subtle" loading={recalculate.loading} onClick={recalculate.run} aria-keyshortcuts="F9" title={action} data-testid="calc-status-action">
            {action}
          </Button>
        </DisabledReason>
      )}
      {notes.map((note) => (
        <Text key={note.text} size="xs" c="dimmed" title={note.hint} data-testid={`calc-status-${note.id}`}>
          {`ⓘ ${note.text}`}
          {note.hint !== undefined && <VisuallyHidden>{` ${note.hint}`}</VisuallyHidden>}
        </Text>
      ))}
    </Group>
  );
}
