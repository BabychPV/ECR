import type { JSX } from 'react';
import { Button, Group, List, Modal, Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { rowDisplayName } from '@/features/permits/history/rowName';
import { t } from '@/shared/i18n';
import type { PasteRejection } from './clipboard';
import { cellKey } from './permissions';
import type { RoundedCell } from './rounding';
import { isOpaqueRowKey } from './rowKeyText';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the grid's rare dialogs - rounded and rejected paste cells,
 * confirmation of an edit outside the access window (`FR-2.16`, single and batch) - are a LAZY module. `DocumentGrid` mounts
 * it on the first opening of any of them and never unmounts it: closing remains a Mantine animation, and a closed
 * dialog behaves the same as before the extraction (`closedDialogProbe`).
 */
export interface GridDialogsProps {
  readonly data: TableSliceDto | undefined;
  readonly rounded: readonly RoundedCell[];
  readonly showRounded: boolean;
  readonly onCloseRounded: () => void;
  readonly rejected: readonly PasteRejection[];
  /** What of the same paste would not have fitted in the table anyway: said at once, not after the next attempt. */
  readonly rejectedClipped: { readonly rows: number; readonly columns: number };
  readonly onCloseRejected: () => void;
  readonly confirmHint: string | null;
  readonly onCancelConfirm: () => void;
  readonly onConfirmEdit: () => void;
  readonly batchCount: number | null;
  readonly onCancelBatch: () => void;
  readonly onConfirmBatch: () => void;
}

export default function GridDialogs({
  data,
  rounded,
  showRounded,
  onCloseRounded,
  rejected,
  rejectedClipped,
  onCloseRejected,
  confirmHint,
  onCancelConfirm,
  onConfirmEdit,
  batchCount,
  onCancelBatch,
  onConfirmBatch,
}: GridDialogsProps): JSX.Element {
  return (
    <>
      <Modal opened={showRounded} onClose={onCloseRounded} title={t('grid.roundedTitle', { count: rounded.length })}>
        <List size="sm">
          {rounded.map((cell) => (
            <List.Item key={cellKey(cell.rowKey, cell.columnCode)}>
              {isOpaqueRowKey(cell.rowKey) ? rowDisplayName(data, cell.rowKey) : cell.rowKey} · {cell.columnCode} — {cell.original} →{' '}
              {cell.applied}
            </List.Item>
          ))}
        </List>
      </Modal>

      <Modal opened={rejected.length > 0} onClose={onCloseRejected} title={t('grid.rejectedTitle')}>
        {/* T5-04: the intro matches the reason; rights and an ambiguous number are not mixed. */}
        {rejected.some((rejection) => rejection.kind === 'guard') && (
          <Text size="sm" mb="sm">
            {t('grid.rejectedHint')}
          </Text>
        )}
        {rejected.some((rejection) => rejection.kind === 'ambiguous') && (
          <Text size="sm" mb="sm">
            {t('grid.rejectedAmbiguousHint')}
          </Text>
        )}
        {rejected.some((rejection) => rejection.kind === 'entry') && (
          <Text size="sm" mb="sm">
            {t('grid.rejectedEntryHint')}
          </Text>
        )}
        <List size="sm">
          {rejected.map((rejection) => (
            <List.Item key={cellKey(rejection.rowKey, rejection.columnCode)}>
              {/* ✎ F13-p229: a row without a label (dynamic) - "row N", not a hexadecimal key (like the rejection banner). */}
              {rowDisplayName(data, rejection.rowKey)} ·{' '}
              {data?.columns.find((column) => column.code === rejection.columnCode)?.header ?? rejection.columnCode} —{' '}
              {rejection.reason}
            </List.Item>
          ))}
        </List>
        {(rejectedClipped.rows > 0 || rejectedClipped.columns > 0) && (
          <Text size="sm" mt="sm">
            {t('grid.pasteClipped', { rows: rejectedClipped.rows, columns: rejectedClipped.columns })}
          </Text>
        )}
      </Modal>

      {/*
       * ⛔ `AllowWithConfirmation` (`FR-2.16`, `#43`). Closing without a button (cross, `Esc`, click outside) is a CANCEL:
       * the value never reached the cell (`onBeforeEdit` blocked it synchronously).
       */}
      <Modal opened={confirmHint !== null} onClose={onCancelConfirm} title={t('grid.confirmTitle')}>
        <Text size="sm" mb="md">
          {confirmHint}
        </Text>
        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onCancelConfirm}>
            {t('grid.confirmCancel')}
          </Button>
          <Button onClick={onConfirmEdit}>{t('grid.confirmProceed')}</Button>
        </Group>
      </Modal>

      {/* ⛔ `ФВ-2.16` for BATCH edits: one dialog per batch; closing without a button - the batch is not applied at all. */}
      <Modal opened={batchCount !== null} onClose={onCancelBatch} title={t('grid.confirmTitle')}>
        <Text size="sm" mb="md">
          {t('grid.batchConfirmBody', { count: batchCount ?? 0 })}
        </Text>
        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onCancelBatch}>
            {t('grid.confirmCancel')}
          </Button>
          <Button onClick={onConfirmBatch}>{t('grid.confirmProceed')}</Button>
        </Group>
      </Modal>
    </>
  );
}
