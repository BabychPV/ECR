import type { ComponentProps, JSX } from 'react';
import { Alert, Box, Button, Stack, Text } from '@mantine/core';
import { SheetLogRow } from '@/features/documents/inspector/SheetLog';
import '@/features/documents/inspector/inspector.css';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { useChangesSinceSubmission } from './changesSinceSubmission';

interface ApproveModalProps
  extends Pick<ComponentProps<typeof ConfirmModal>, 'opened' | 'title' | 'text' | 'consequences' | 'isPending' | 'onClose'> {
  readonly documentId: number;
  readonly sheetDefId: number;
  readonly periodKey: number;
  readonly sheetCopyId: number | null;
  readonly sheetCode: string;
  /** How many numbers came while the person was reading; the last approval was refused because of them. */
  readonly newerChanges: number | null;
  /** Gets the token of the list that is on the screen. */
  readonly onConfirm: (seenChanges: string | null) => void;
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
  const reading = list.isFetching && !list.isFetchingNextPage;

  return (
    <ConfirmModal
      {...dialog}
      opened={opened}
      verb={t('workflow.approve')}
      danger={false}
      confirmDisabled={first === undefined || reading || list.error !== null}
      onConfirm={() => onConfirm(first?.token ?? null)}
    >
      <Stack gap="xs" data-approve-changes="">
        {newerChanges !== null && (
          <Alert color="statusWarning" role="alert" data-approve-newer="">
            {t('workflow.changedSinceSeen', { count: String(newerChanges) })}
          </Alert>
        )}
        {list.error !== null && <ErrorAlert error={list.error} onRetry={() => void list.refetch()} />}
        {list.error === null && first === undefined && (
          <Text size="sm" c="dimmed" role="status">
            {t('inspector.loading')}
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
