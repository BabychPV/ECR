import { useEffect, useMemo, useRef, type JSX } from 'react';
import { Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { DocumentTableDto } from '@/api/types';
import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { t } from '@/shared/i18n';
import { requestCellNavigation } from './cellNavigation';
import { sinceSubmissionKey } from './sinceSubmissionKey';
import { publishSinceSubmission, sinceSubmissionCellKey, type ShowValue, type SinceSubmissionMark } from './sinceSubmissionMarks';

type ChangedCells = components['schemas']['ChangedCellsDto'];

/** The words of a mark: the submitted value in the format the grid gives. */
export function sinceSubmissionMark(submittedValue: string | null, source: string | null): SinceSubmissionMark {
  const shown = (show: ShowValue): string => (submittedValue === null ? t('grid.sinceSubmission.empty') : show(submittedValue));

  return {
    hint: (show) =>
      source === null
        ? t('grid.sinceSubmission.hint', { value: shown(show) })
        : t('grid.sinceSubmission.hintSource', { value: shown(show), source }),
    submitted: (show) => t('grid.sinceSubmission.submitted', { value: shown(show) }),
  };
}

/** The server answered with a refusal; otherwise the connection was lost on the way. */
function answered(error: unknown): boolean {
  return (error as { problem?: { status?: number } } | null)?.problem?.status !== undefined;
}

export interface SinceSubmissionProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Tables of the opened sheet, or of one copy of it. */
  readonly tables: readonly DocumentTableDto[];
}

/**
 * Which cells of the sheet aren't the submitted ones any more: marks for the grids, and one line above them with their number and
 * «Next changed cell» through all the tables of the sheet.
 *
 * ⚠ Mounted only while something of the sheet is submitted (`SheetWorkspace`), and the answer isn't kept after that: a sheet returned
 * and submitted again must not show the frames of the earlier submission for a moment.
 */
export default function SinceSubmission({ documentId, periodKey, tables }: SinceSubmissionProps): JSX.Element | null {
  const sheetDefId = tables[0]?.sheetDefId ?? 0;
  const sheetCopyId = tables[0]?.sheetCopyId ?? null;
  // A failed read is said in the line of the number: silence would mean «nothing was changed after the submission».
  const { data, dataUpdatedAt, errorUpdatedAt, isFetching, refetch } = useQuery({
    queryKey: sinceSubmissionKey(documentId, periodKey, sheetDefId, sheetCopyId),
    queryFn: () =>
      apiFetch<ChangedCells>(
        `/api/v1/documents/${String(documentId)}/sheets/${String(sheetDefId)}/cells-changed-since-submission`
          + `?periodKey=${String(periodKey)}${sheetCopyId === null ? '' : `&sheetCopyId=${String(sheetCopyId)}`}`,
      ),
    gcTime: 0,
    // The server may have worked on it until its time limit: once it has answered, only the person asks again.
    retry: (failures, error) => !answered(error) && failures < 2,
    refetchOnWindowFocus: false,
  });
  const cells = useMemo(() => (Array.isArray(data?.cells) ? data.cells : []), [data]);

  useEffect(() => {
    const byTable = new Map<string, Map<string, SinceSubmissionMark>>();
    for (const cell of cells) {
      const table = byTable.get(cell.tableCode) ?? new Map<string, SinceSubmissionMark>();
      table.set(sinceSubmissionCellKey(cell.rowKey, cell.columnCode), sinceSubmissionMark(cell.submittedValue, cell.source));
      byTable.set(cell.tableCode, table);
    }
    publishSinceSubmission(byTable);
  }, [cells]);
  useEffect(() => () => publishSinceSubmission(null), []);

  const visited = useRef(-1);
  useEffect(() => {
    visited.current = -1;
  }, [cells]);
  const next = (): void => {
    for (let step = 1; step <= cells.length; step += 1) {
      const index = (visited.current + step) % cells.length;
      const cell = cells[index];
      const table = tables.find((candidate) => candidate.tableCode === cell?.tableCode);
      if (cell === undefined || table === undefined) continue;
      visited.current = index;
      requestCellNavigation({
        tableDefId: table.tableDefId,
        tableInstanceId: table.tableInstanceId,
        rowKey: cell.rowKey,
        columnCode: cell.columnCode,
        keepPage: true,
      });

      return;
    }
  };

  // Also while it is read again: the line leaves when an answer has come, not when the person asks for one.
  if (errorUpdatedAt > dataUpdatedAt) {
    const failed = t('grid.sinceSubmission.failed');
    const again = (): void => {
      if (!isFetching) void refetch();
    };

    return (
      <NoticeSlot
        id={`since-submission:${String(sheetDefId)}`}
        priority={6}
        tone="info"
        text={failed}
        actions={[{ label: t('common.retry'), run: again, testId: 'since-submission-retry' }]}
        testId="notice-since-submission"
      >
        <div data-testid="since-submission-failed">
          <Text size="sm">{failed}</Text>
          <button type="button" className="ecr-full-btn" aria-busy={isFetching} onClick={again} data-testid="since-submission-retry">
            {t('common.retry')}
          </button>
        </div>
      </NoticeSlot>
    );
  }

  const notCompared = data?.resultsNotCompared ?? 0;
  const more = data?.moreCells === true;
  if (cells.length === 0 && !more && notCompared === 0) return null;

  const count = more && cells.length === 0
    ? t('grid.sinceSubmission.newestSame')
    : t(more ? 'grid.sinceSubmission.atLeast' : 'grid.sinceSubmission.count', { count: String(cells.length) });
  const missing = notCompared === 0 ? null : t('grid.sinceSubmission.resultsNotCompared', { count: String(notCompared) });

  return (
    <NoticeSlot
      id={`since-submission:${String(sheetDefId)}`}
      priority={6}
      tone="info"
      text={cells.length === 0 && !more ? (missing ?? '') : count}
      actions={cells.length === 0 ? [] : [{ label: t('grid.sinceSubmission.next'), run: next, testId: 'since-submission-next' }]}
      testId="notice-since-submission"
      data={{ 'data-since-submission-count': String(cells.length) }}
    >
      <div data-testid="since-submission-details">
        {(cells.length > 0 || more) && <Text size="sm">{count}</Text>}
        {missing !== null && <Text size="sm">{missing}</Text>}
        {cells.length > 0 && (
          <button type="button" className="ecr-full-btn" onClick={next} data-testid="since-submission-next">
            {t('grid.sinceSubmission.next')}
          </button>
        )}
      </div>
    </NoticeSlot>
  );
}
