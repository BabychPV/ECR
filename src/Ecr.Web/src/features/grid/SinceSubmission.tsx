import { useEffect, useMemo, useRef, type JSX } from 'react';
import { createPortal } from 'react-dom';
import { Text, VisuallyHidden } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { useHeadSlot } from '@/features/documents/header/headSlots';
import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { periodOfTable, type PageTable } from '@/features/documents/tablesByMonth';
import { t } from '@/shared/i18n';
import { requestCellNavigation } from './cellNavigation';
import { SinceSubmissionButton } from './SinceSubmissionButton';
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
  readonly tables: readonly PageTable[];
}

/** The marks of one month. A failed read is said with its «Retry»: silence would mean «nothing was changed after the submission». */
function useChangedCells(documentId: number, periodKey: number, sheetDefId: number, sheetCopyId: number | null, enabled: boolean) {
  return useQuery({
    queryKey: sinceSubmissionKey(documentId, periodKey, sheetDefId, sheetCopyId),
    queryFn: () =>
      apiFetch<ChangedCells>(
        `/api/v1/documents/${String(documentId)}/sheets/${String(sheetDefId)}/cells-changed-since-submission`
          + `?periodKey=${String(periodKey)}${sheetCopyId === null ? '' : `&sheetCopyId=${String(sheetCopyId)}`}`,
      ),
    enabled,
    gcTime: 0,
    // The server may have worked on it until its time limit: once it has answered, only the person asks again.
    retry: (failures, error) => !answered(error) && failures < 2,
    refetchOnWindowFocus: false,
  });
}

const cellsOf = (data: ChangedCells | undefined): ChangedCells['cells'] => (Array.isArray(data?.cells) ? data.cells : []);

/**
 * Which cells of the sheet aren't the submitted ones any more: marks for the grids, and a button left of «Discussion» with their number
 * and «Next changed cell» through all the tables of the sheet. In the full-screen table the button stands in the bar of the table.
 *
 * ⚠ Mounted only while something of the sheet is submitted (`SheetWorkspace`), and the answer isn't kept after that: a sheet returned
 * and submitted again must not show the frames of the earlier submission for a moment.
 */
export default function SinceSubmission({ documentId, periodKey, tables }: SinceSubmissionProps): JSX.Element | null {
  const sheetDefId = tables[0]?.sheetDefId ?? 0;
  const sheetCopyId = tables[0]?.sheetCopyId ?? null;
  const page = useChangedCells(documentId, periodKey, sheetDefId, sheetCopyId, true);
  // F337: a table of source events may show another month: its marks are those of that month, never of the period of the page.
  const eventMonth = tables.map((table) => periodOfTable(table, periodKey)).find((own) => own !== periodKey) ?? null;
  const ofMonth = useChangedCells(documentId, eventMonth ?? periodKey, sheetDefId, sheetCopyId, eventMonth !== null);
  const month = eventMonth === null ? null : ofMonth;
  const headPlace = useHeadSlot('changes');
  const fullPlace = useHeadSlot('changesFull');
  const place = fullPlace ?? headPlace;
  const pageData = page.data;
  const monthData = month?.data;
  const cells = useMemo(() => {
    if (eventMonth === null) return cellsOf(pageData);
    const inMonth = new Set(tables.filter((table) => periodOfTable(table, periodKey) !== periodKey).map((table) => table.tableCode));

    return [
      ...cellsOf(pageData).filter((cell) => !inMonth.has(cell.tableCode)),
      ...cellsOf(monthData).filter((cell) => inMonth.has(cell.tableCode)),
    ];
  }, [pageData, monthData, eventMonth, tables, periodKey]);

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
  const failedReads = [page, month].filter((read) => read !== null && read.errorUpdatedAt > read.dataUpdatedAt);
  if (failedReads.length > 0) {
    const failed = t('grid.sinceSubmission.failed');
    const again = (): void => {
      for (const read of failedReads) if (read !== null && !read.isFetching) void read.refetch();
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
          <button type="button" className="ecr-full-btn" aria-busy={failedReads.some((read) => read?.isFetching)} onClick={again} data-testid="since-submission-retry">
            {t('common.retry')}
          </button>
        </div>
      </NoticeSlot>
    );
  }

  // Both answers count the results of the month columns: the larger number, not the sum.
  const notCompared = Math.max(pageData?.resultsNotCompared ?? 0, monthData?.resultsNotCompared ?? 0);
  const more = pageData?.moreCells === true || monthData?.moreCells === true;

  const count = more && cells.length === 0
    ? t('grid.sinceSubmission.newestSame')
    : t(more ? 'grid.sinceSubmission.atLeast' : 'grid.sinceSubmission.count', { count: String(cells.length) });
  const missing = notCompared === 0 ? null : t('grid.sinceSubmission.resultsNotCompared', { count: String(notCompared) });

  const sentences = [cells.length > 0 || more ? count : null, missing].filter((text) => text !== null);
  // The number appears without a word: the region is here before it, so its text is read out when it comes or changes.
  const announced = (
    <VisuallyHidden role="status" data-testid="since-submission-status">
      {place === null ? '' : sentences.join(' ')}
    </VisuallyHidden>
  );
  if (sentences.length === 0) return announced;

  return (
    <>
      {announced}
      {place !== null &&
        createPortal(
          <SinceSubmissionButton
            count={cells.length}
            more={more}
            sentences={sentences}
            next={cells.length === 0 ? null : next}
            // The full-screen table covers the inspector.
            details={fullPlace === null}
          />,
          place,
        )}
      <NoticeSlot
        quiet
        id={`since-submission:${String(sheetDefId)}`}
        priority={6}
        tone="info"
        text={sentences.join(' ')}
      >
        <div className="ecr-notice-facts" data-testid="since-submission-details">
          {sentences.map((text) => (
            <Text key={text} size="sm">
              {text}
            </Text>
          ))}
          {cells.length > 0 && (
            <button type="button" className="ecr-full-btn" onClick={next} data-testid="since-submission-next">
              {t('grid.sinceSubmission.next')}
            </button>
          )}
        </div>
      </NoticeSlot>
    </>
  );
}
