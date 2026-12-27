import type { ComponentProps, JSX } from 'react';
import { Alert, Box, Button, Stack, Text } from '@mantine/core';
import { SheetLogRow } from '@/features/documents/inspector/SheetLog';
import '@/features/documents/inspector/inspector.css';
import { EcrApiError } from '@/api/client';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { formatDateTime } from '@/shared/format/datetime';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { useChangesSinceSubmission } from './changesSinceSubmission';
import { outOfDateLines, type OutOfDateFacts } from './outOfDate';

interface ApproveModalProps
  extends Pick<ComponentProps<typeof ConfirmModal>, 'opened' | 'title' | 'text' | 'consequences' | 'isPending' | 'onClose'> {
  readonly documentId: number;
  readonly sheetDefId: number;
  readonly periodKey: number;
  readonly sheetCopyId: number | null;
  readonly sheetCode: string;
  /** How many numbers came while the person was reading; the last approval was refused because of them. */
  readonly newerChanges: number | null;
  /** The last approval was refused: what the person had confirmed about out-of-date numbers was not true any more. */
  readonly readAgain: boolean;
  /** Gets the token of the list that is on the screen, and the mark of the out-of-date numbers the person confirms. */
  readonly onConfirm: (seenChanges: string | null, confirmedOutOfDate: string | null) => void;
}

/** Why the numbers are out of date, sheet by sheet, and what to do instead of approving them. */
function OutOfDate({ facts }: { readonly facts: OutOfDateFacts }): JSX.Element {
  const lines = outOfDateLines(facts, usePeriodName());
  return (
    <Alert color="statusWarning" title={t('workflow.outOfDate.title')} data-approve-out-of-date="">
      <Stack gap="xs">
        <Text size="sm">
          {facts.state === 'neverCalculated'
            ? t('workflow.outOfDate.neverCalculated')
            : facts.calculatedAt == null
              ? t('workflow.outOfDate.sourcesOnly')
              : t('workflow.outOfDate.changed', { date: formatDateTime(facts.calculatedAt) })}
        </Text>
        {lines.length > 0 && (
          <Box role="list" aria-label={t('workflow.outOfDate.list')} tabIndex={0} style={{ maxHeight: '30vh', overflowY: 'auto' }}>
            {lines.map((line, index) => (
              <Text key={index} size="sm" role="listitem" style={{ overflowWrap: 'anywhere' }}>
                {line}
              </Text>
            ))}
          </Box>
        )}
        {facts.hiddenSheets > 0 && (
          <Text size="sm" data-approve-out-of-date-hidden="">
            {t('workflow.outOfDate.hidden', { count: String(facts.hiddenSheets) })}
          </Text>
        )}
        <Text size="sm">{t('workflow.outOfDate.whatToDo')}</Text>
      </Stack>
    </Alert>
  );
}

/**
 * The approval of a sheet: which numbers changed after its submission, then the decision.
 *
 * ⛔ Until the list is on the screen there is nothing to approve: the decision belongs to the numbers the person saw, so the
 * button waits for the list, and a list that failed to load offers to load it again.
 */
export function ApproveModal({
  opened,
  documentId,
  sheetDefId,
  periodKey,
  sheetCopyId,
  sheetCode,
  newerChanges,
  readAgain,
  onConfirm,
  ...dialog
}: ApproveModalProps): JSX.Element {
  const list = useChangesSinceSubmission(documentId, sheetDefId, periodKey, sheetCopyId, opened);
  const pages = list.data?.pages ?? [];
  // The oldest token: whatever came between two pages has not been on the screen as a whole.
  const first = pages[0];
  const items = pages.flatMap((page) => (Array.isArray(page.items) ? page.items : []));
  const totals = first?.totals;
  const waiting = totals ? totals.rowsWaitToAdd + totals.rowsWaitToRemove > 0 : false;
  const outOfDate = first?.outOfDate ?? null;
  // The server says «not found» also when the person may not see the list; asking again changes nothing then.
  const noRight = list.error instanceof EcrApiError && (list.error.problem.status === 403 || list.error.problem.status === 404);
  const reading = list.isFetching && !list.isFetchingNextPage;

  return (
    <ConfirmModal
      {...dialog}
      opened={opened}
      verb={outOfDate === null ? t('workflow.approve') : t('workflow.outOfDate.approve')}
      danger={false}
      confirmDisabled={first === undefined || reading || list.error !== null}
      onConfirm={() => onConfirm(first?.token ?? null, outOfDate?.hash ?? null)}
    >
      <Stack gap="xs" data-approve-changes="">
        {newerChanges !== null && (
          <Alert color="statusWarning" role="alert" data-approve-newer="">
            {t('workflow.changedSinceSeen', { count: String(newerChanges) })}
          </Alert>
        )}
        {readAgain && (
          <Alert color="statusWarning" role="alert" data-approve-read-again="">
            {t('workflow.outOfDate.readAgain')}
          </Alert>
        )}
        {outOfDate !== null && <OutOfDate facts={outOfDate} />}
        {list.error !== null && !reading && <ErrorAlert error={list.error} onRetry={noRight ? undefined : () => void list.refetch()} />}
        {noRight && !reading && (
          <Text size="sm" data-approve-no-right="">
            {t('workflow.changesSinceSubmission.noRight')}
          </Text>
        )}
        {(first === undefined ? list.error === null || reading : list.error !== null && reading) && (
          <Text size="sm" c="dimmed" role="status">
            {t('workflow.changesSinceSubmission.reading')}
          </Text>
        )}
        {totals && totals.resultChanges > 0 && (
          <Text size="sm" fw={500} data-approve-results="">
            {t('workflow.resultsSinceSubmission', { count: String(totals.resultChanges) })}
          </Text>
        )}
        {totals && waiting && (
          <Text size="sm" data-approve-waiting-rows="">
            {t('workflow.rowsWaitForReturn', { added: String(totals.rowsWaitToAdd), removed: String(totals.rowsWaitToRemove) })}
          </Text>
        )}
        {first !== undefined && items.length === 0 && !list.hasNextPage && totals?.resultChanges === 0 && (
          <Text size="sm" c="dimmed">
            {t('workflow.noChangesSinceSubmission')}
          </Text>
        )}
        {first?.mayMissEntries && (
          <Text size="xs" c="dimmed" data-approve-may-miss="">
            {t('inspector.sheetHistoryMayMiss')}
          </Text>
        )}
        {totals && (items.length > 0 || list.hasNextPage) && (
          <>
            <Text size="sm" fw={500} data-approve-totals="">
              {t(totals.moreCells ? 'workflow.changesSinceSubmissionAtLeast' : 'workflow.changesSinceSubmission', {
                cells: String(totals.cells),
              })}
            </Text>
            <Box
              role="list"
              aria-label={t('workflow.changesSinceSubmissionList')}
              tabIndex={0}
              style={{ maxHeight: '40vh', overflowY: 'auto' }}
            >
              {items.map((item, index) => (
                <SheetLogRow key={index} item={item} sheetCode={sheetCode} year={false} />
              ))}
              {list.hasNextPage && (
                <Button
                  size="xs"
                  variant="subtle"
                  loading={list.isFetchingNextPage}
                  onClick={() => void list.fetchNextPage()}
                  data-approve-more=""
                >
                  {t('inspector.history.loadMore')}
                </Button>
              )}
            </Box>
          </>
        )}
      </Stack>
    </ConfirmModal>
  );
}
