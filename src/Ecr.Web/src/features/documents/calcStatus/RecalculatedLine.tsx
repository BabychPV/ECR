import { useState, type JSX } from 'react';
import { Text } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { formatTime } from '@/shared/format';
import { afterFormulasOf, type AfterFormulas } from './calcStatusModel';
import { useOwnRecalculation } from './ownRecalculation';
import { calcStatusQuery, knowsJobsOfLastEdit, validCalcStatus } from './useDocumentCalcStatus';

interface RecalculatedLineProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** The formulas job of the last edit that has succeeded; `null` - there is nothing to say. */
  readonly jobId: string | null;
  /** When its end was seen, as a text. */
  readonly formulasAt: string | null;
  /** The rows are being read again: nothing is said over old numbers. */
  readonly reading?: boolean;
  /** Whether the rows on the screen are the new ones (`DrawnTable.problem`). */
  readonly problem?: 'held' | 'notRead' | null;
}

const Marks = {
  calculating: 'calculating',
  otherMonths: 'otherMonths',
  failed: 'failedAfter',
  stale: 'stale',
  owed: 'owed',
  unread: 'unread',
} as const satisfies Partial<Record<AfterFormulas, string>>;

function wordsOf(state: Exclude<AfterFormulas, 'checking' | 'done'>): string {
  switch (state) {
    case 'calculating':
      return t('grid.formulasReady.calculating');
    case 'otherMonths':
      return t('grid.formulasReady.otherMonths');
    case 'failed':
      return t('grid.formulasReady.failed');
    case 'stale':
      return t('grid.formulasReady.stale');
    case 'owed':
      return t('grid.formulasReady.owed');
    case 'unread':
      return t('grid.formulasReady.unread');
  }
}

/**
 * F80: the line above a table after an edit. It used to follow only the formulas and said «Recalculated» while the header, which follows
 * `calc-status`, still waited for the methodologies. Now both read one answer; the line asks for nothing itself. A component of its own, so
 * that an answer every second draws this line again and not the grid.
 */
export function RecalculatedLine({ jobId, formulasAt, ...rest }: RecalculatedLineProps): JSX.Element | null {
  return jobId === null || formulasAt === null ? null : <Line key={jobId} formulasAt={formulasAt} {...rest} />;
}

function Line({
  documentId, periodKey, formulasAt, reading = false, problem = null,
}: Omit<RecalculatedLineProps, 'jobId' | 'formulasAt'> & { readonly formulasAt: string }): JSX.Element | null {
  const queryClient = useQueryClient();
  const query = useQuery({ ...calcStatusQuery(documentId, periodKey), enabled: false });
  // After a failure the next attempt does not turn the words back into «Recalculating» every time.
  const asking = query.isFetching && query.errorUpdatedAt <= query.dataUpdatedAt;
  const own = useOwnRecalculation(documentId, periodKey);
  const state = afterFormulasOf(validCalcStatus(query.data), periodKey, knowsJobsOfLastEdit(queryClient, documentId, periodKey), asking, own);
  // Derived state: with a run after the formulas the time is that of the end of the last job, not of the formulas.
  const [run, setRun] = useState<{ readonly endedAt: number | null } | null>(null);
  const waiting = state !== 'done' && state !== 'checking';
  if (waiting && (run === null || run.endedAt !== null)) setRun({ endedAt: null });
  if (state === 'done' && run !== null && run.endedAt === null) setRun({ endedAt: query.dataUpdatedAt });
  if (reading) return null;

  const [mark, text] = ((): readonly [string, string] => {
    if (state === 'checking') return ['running', t('grid.recalculating')];
    if (state !== 'done') return [Marks[state], wordsOf(state)];
    if (problem === 'notRead') return ['notRead', t('grid.recalculatedNotRead')];
    if (problem === 'held') return ['held', t('grid.recalculatedHeld')];
    return ['succeeded', t('grid.recalculated', { time: run?.endedAt == null ? formulasAt : formatTime(new Date(run.endedAt)) })];
  })();

  return (
    <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status={mark} title={text}>
      {text}
    </Text>
  );
}
