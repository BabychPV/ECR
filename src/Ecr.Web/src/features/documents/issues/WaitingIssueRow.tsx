import { useRef, useState, type JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { refreshCalcIssues } from '@/features/calculationIssues/refreshIssues';
import type { DocumentTableDto } from '@/api/types';
import { auditValueText } from '@/features/audit/auditValue';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { atLineStart } from '@/features/grid/rowKeyText';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import type { IssueNames, IssueTarget } from './documentIssuesModel';
import type { IssueReopenAction } from './issueReopenAction';
import { sheetTabKey } from '../sheetCopies/sheetCopyTypes';
import { usePeriodName, type PeriodName } from '../documentPeriod';
import { tableOfWaiting, waitingCellName, waitingMonths } from './waitingIssues';
import { decideWaitingValues, getWaitingValues, type WaitingIssue, type WaitingIssueValue } from './waitingValuesApi';

/** Values shown before "Show all". */
const FirstValues = 3;
/** Values the server gives at once. */
const PageSize = 100;
/** Months with a button of their own; the text names all of them, and after a reopening the next ones come. */
const ReopenButtons = 3;

export interface WaitingContext {
  readonly documentId: number;
  /** Period on the screen; of a yearly document any of its year. */
  readonly periodKey: number;
  readonly tables: readonly DocumentTableDto[];
  readonly names: IssueNames;
  readonly onGo: (target: IssueTarget) => void;
}

interface WaitingIssueRowProps extends WaitingContext {
  readonly issue: WaitingIssue;
  readonly problem: string;
  readonly sheetName: string;
  /** Tab of the sheet on the screen. */
  readonly activeSheet: string | null;
  /** Reopening of the sheet on the screen; `null` — the person has no such action. */
  readonly reopen: IssueReopenAction | null;
  /** Go to the sheet of the issue; absent — it is on the screen. */
  readonly onGoSheet?: (() => void) | undefined;
}

/** As the table shows it: the two numbers have the same digits after the point. */
function shownValue(value: string | null, cell: WaitingIssueValue): string {
  return value === null ? t('issues.waiting.empty') : auditValueText(value, cell.dataType, cell.scale);
}

/** Which source, who left the approved value and when: two values of one group may have been left by two people. */
function leftText(value: WaitingIssueValue): string {
  const by = { name: value.leftBy ?? '—', date: value.leftAt === null ? '—' : formatDateTime(value.leftAt) };

  return value.sourceName === null ? t('issues.waiting.leftValue', by) : t('issues.waiting.leftValueOf', { ...by, source: value.sourceName });
}

/** Cell, what is approved, what the source has; of the values left as approved also who left them and when. Mounted per stamp. */
function ValuesTable({ issue, documentId, periodKey, tables, names }: Omit<WaitingContext, 'onGo'> & { readonly issue: WaitingIssue }): JSX.Element | null {
  const queryClient = useQueryClient();
  const [all, setAll] = useState(false);
  const [next, setNext] = useState<readonly WaitingIssueValue[]>([]);
  const known = [...issue.values, ...next];
  const reading = useRef(false);
  const more = useMutation({
    mutationFn: () => getWaitingValues(documentId, periodKey, issue, known.length),
    onSuccess: (page) => setNext((before) => [...before, ...page.items]),
    // The values are others than those on the screen: the list is read again.
    onError: () => refreshCalcIssues(queryClient, documentId),
    onSettled: () => {
      reading.current = false;
    },
  });
  const moreLoading = usePendingLoading(more.isPending);
  // A second press before the answer would put the same values in twice. A flag of its own: `isPending` is known only after the next render.
  const readMore = (): void => {
    if (reading.current) return;
    reading.current = true;
    more.mutate();
  };
  if (issue.values.length === 0) return null;
  const values = all ? known : known.slice(0, FirstValues);

  return (
    <>
      <table className="ecr-waiting-values">
        <thead>
          <tr>
            <th scope="col">{t('issues.waiting.cell')}</th>
            <th scope="col">{issue.state === 'Waiting' ? t('issues.waiting.approved') : t('issues.waiting.inTable')}</th>
            <th scope="col">{t('issues.waiting.fromSource')}</th>
          </tr>
        </thead>
        <tbody>
          {values.map((value) => (
            <tr key={keyOf(value)} data-waiting-cell={`${value.rowKey}|${value.columnCode}`}>
              <th scope="row">
                {atLineStart(waitingCellName(value, tables, names))}
                {issue.left && (
                  <Text size="xs" c="dimmed" fw={400} data-waiting-left-value="">
                    {leftText(value)}
                  </Text>
                )}
              </th>
              <td>{value.rowExists ? shownValue(value.approved, value) : t('issues.waiting.newRow')}</td>
              <td className="ecr-waiting-new">{shownValue(value.source, value)}</td>
            </tr>
          ))}
        </tbody>
      </table>
      {!all && issue.values.length > FirstValues && (
        <Button size="xs" variant="subtle" onClick={() => setAll(true)} data-waiting-all="">
          {t('issues.waiting.more', { count: issue.count })}
        </Button>
      )}
      {all && issue.count > known.length && (
        <Group gap="xs">
          <Text size="xs" c="dimmed">
            {t('issues.waiting.first', { shown: known.length, count: issue.count })}
          </Text>
          <Button size="xs" variant="subtle" loading={moreLoading} onClick={readMore} data-waiting-next="">
            {t('issues.waiting.next', { count: Math.min(PageSize, issue.count - known.length) })}
          </Button>
        </Group>
      )}
    </>
  );
}

const keyOf = (value: WaitingIssueValue): string =>
  [value.sheetCode, value.tableCode, value.sheetCopyId, value.periodKey, value.rowKey, value.columnCode, value.sourceName].join('|');

function useDecision(documentId: number, issue: WaitingIssue): { readonly decide: (left: boolean) => void; readonly pending: boolean } {
  const queryClient = useQueryClient();
  const byRightOf = issue.blocking.find((held) => held.canDecide);
  const mutation = useMutation({
    mutationFn: (left: boolean) =>
      decideWaitingValues(documentId, {
        sheetDefId: byRightOf?.sheetDefId ?? 0,
        periodKey: byRightOf?.periodKey ?? 0,
        sheetCopyId: byRightOf?.sheetCopyId ?? null,
        stamp: issue.stamp,
        left,
      }),
    // Also after a refusal: the values are others than those on the screen. No number has changed, so the tables are not read again; the
    // history has a new line and the document list another count.
    onSettled: () => {
      refreshCalcIssues(queryClient, documentId);
      void queryClient.invalidateQueries({ queryKey: ['documents'] });

      return queryClient.invalidateQueries({
        predicate: (query) => query.queryKey[0] === 'document' && query.queryKey[1] === documentId && query.queryKey.some((part) => typeof part === 'string' && part.includes('history')),
      });
    },
  });

  return { decide: (left) => mutation.mutate(left), pending: mutation.isPending };
}

/** Why the values wait and what to do, in the order a person asks. */
function hintsOf(issue: WaitingIssue, tables: readonly DocumentTableDto[], canDecide: boolean, closed: boolean, nameOf: PeriodName): string[] {
  if (issue.state === 'BeingWritten') return [t('issues.waiting.beingWrittenHint')];
  if (issue.state === 'Stuck') {
    const sources = [...new Set(issue.values.map((value) => value.sourceName).filter((name): name is string => name !== null))];

    return [t('issues.waiting.stuckHint', { source: sources.join(', ') })];
  }
  if (issue.blocking.length === 0) return [t('issues.waiting.otherSheetHint')];

  const months = waitingMonths(issue, tables, nameOf);
  const hints = [
    issue.blocking.length > 1
      ? t('issues.waiting.whyAll', { months })
      : !canDecide
        ? t('issues.waiting.noRight', { month: months })
        : closed
          ? t('issues.waiting.whyClosed', { month: months })
          : t('issues.waiting.why', { month: months }),
  ];
  if (issue.blocking.length > 1 && !canDecide) hints.push(t('issues.waiting.askApprover'));
  if (issue.otherSheet) hints.push(t('issues.waiting.alsoOtherSheet'));
  if (canDecide && issue.count > issue.values.length) hints.push(t('issues.waiting.leaveAll', { count: issue.count }));

  return hints;
}

/** One issue "values of the source wait for an approved month": the numbers, why, and both answers side by side. */
export function WaitingIssueRow({ issue, problem, sheetName, documentId, periodKey, tables, names, activeSheet, reopen, onGo, onGoSheet }: WaitingIssueRowProps): JSX.Element {
  const { decide, pending } = useDecision(documentId, issue);
  const periodName = usePeriodName();
  const canDecide = issue.blocking.some((held) => held.canDecide);
  const here = issue.blocking.filter((held) => held.canDecide && held.sheetCode !== null && sheetTabKey(held.sheetCode, held.sheetCopyId ?? null) === activeSheet);
  const reopenable = here.filter((held) => reopen !== null && reopen.months.includes(held.periodKey));
  const first = issue.values.find((value) => value.rowExists && tableOfWaiting(value, tables) !== undefined);
  const writing = issue.state === 'BeingWritten';

  return (
    <div className="ecr-issue" data-severity={writing ? 'Info' : 'Warning'} data-issue-kind="waiting" data-waiting-state={issue.state} data-waiting-periods={issue.blocking.map((held) => held.periodKey).join(' ')} tabIndex={-1}>
      <span className="ecr-insp-sev" aria-hidden="true">
        <svg width={16} height={16} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" focusable="false">
          <path d={writing ? 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM12 7v5l3 2' : 'M12 4l9 16H3zM12 10v4M12 17v.5'} />
        </svg>
      </span>
      <div className="ecr-issue-text">
        <Text size="sm" fw={500} data-issue-problem="">
          {problem}
        </Text>
        <Text size="xs" c="dimmed">
          {t('issues.waiting.since', { sheet: sheetName, date: formatDateTime(issue.since) })}
        </Text>
        <ValuesTable key={issue.stamp} issue={issue} documentId={documentId} periodKey={periodKey} tables={tables} names={names} />
        {hintsOf(issue, tables, canDecide, here.length > 0 && reopenable.length === 0, periodName).map((hint) => (
          <Text key={hint} size="xs" data-issue-why="">
            {hint}
          </Text>
        ))}
        <Group gap="xs" mt="xs" wrap="wrap" className="ecr-issue-actions">
          {reopenable.slice(0, ReopenButtons).map((held) => (
            <Button key={held.periodKey} size="xs" variant="default" onClick={() => reopen?.ask(held.periodKey)} data-waiting-reopen={held.periodKey}>
              {t('issues.waiting.reopen', { month: periodName(held.periodKey) })}
            </Button>
          ))}
          {canDecide && (
            <Button size="xs" variant="default" loading={pending} onClick={() => decide(true)} data-waiting-leave="">
              {t('issues.waiting.leave')}
            </Button>
          )}
          {onGoSheet !== undefined && (
            <Button size="xs" variant="subtle" onClick={onGoSheet} data-issue-go-sheet="">
              {t('inspector.issues.goToSheet')}
            </Button>
          )}
          {onGoSheet === undefined && first !== undefined && (
            <Button
              size="xs"
              variant="subtle"
              onClick={() => onGo({ type: 'cell', tableInstanceId: tableOfWaiting(first, tables)!.tableInstanceId, rowKey: first.rowKey, columnCode: first.columnCode })}
              data-issue-go=""
            >
              {t('issues.waiting.goTo')}
            </Button>
          )}
        </Group>
      </div>
    </div>
  );
}

function LeftGroup({ issue, sheetName, documentId, periodKey, tables, names }: WaitingContext & { readonly issue: WaitingIssue; readonly sheetName: string }): JSX.Element {
  const { decide, pending } = useDecision(documentId, issue);
  const periodName = usePeriodName();

  return (
    <div className="ecr-waiting-left-group" data-waiting-left={issue.blocking.map((held) => held.periodKey).join(' ')}>
      <Text size="sm" fw={500}>
        {waitingMonths(issue, tables, periodName)}
      </Text>
      <Text size="xs" c="dimmed">
        {t('issues.waiting.leftBy', { sheet: sheetName, name: issue.leftBy ?? '—', date: issue.leftAt === null ? '—' : formatDateTime(issue.leftAt) })}
      </Text>
      <ValuesTable issue={issue} documentId={documentId} periodKey={periodKey} tables={tables} names={names} />
      {issue.hiddenCount > 0 && (
        <Text size="xs" c="dimmed" data-waiting-left-hidden="">
          {t('issues.waiting.leftHidden', { count: issue.hiddenCount })}
        </Text>
      )}
      {issue.blocking.some((held) => held.canDecide) && (
        <Button size="xs" variant="default" loading={pending} onClick={() => decide(false)} data-waiting-take-back="">
          {t('issues.waiting.takeBack')}
        </Button>
      )}
    </div>
  );
}

/** The quiet line at the end of the list: which values are left as approved now, by whom, and the way back. */
export function LeftAsApproved({ left, sheetNameOf, ...context }: WaitingContext & {
  readonly left: readonly WaitingIssue[];
  readonly sheetNameOf: (issue: WaitingIssue) => string;
}): JSX.Element | null {
  const [open, setOpen] = useState(false);
  if (left.length === 0) return null;

  return (
    <div className="ecr-waiting-left" data-waiting-left-list="">
      <Button size="xs" variant="subtle" aria-expanded={open} onClick={() => setOpen((value) => !value)} data-waiting-left-toggle="">
        {`${open ? '▴' : '▾'} ${t('issues.waiting.leftFooter', { count: left.reduce((sum, issue) => sum + issue.count, 0) })}`}
      </Button>
      {open && (
        <Text size="xs" c="dimmed" data-waiting-left-now="">
          {t('issues.waiting.leftNow')}
        </Text>
      )}
      {open &&
        left.map((issue) => (
          <LeftGroup key={issue.stamp} issue={issue} sheetName={sheetNameOf(issue)} {...context} />
        ))}
    </div>
  );
}
