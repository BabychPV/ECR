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
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`): рідкісні діалоги сітки — округлені й відхилені комірки вставки,
 * підтвердження правки поза вікном доступу (`ФВ-2.16`, одиничне й пакетне) — ЛІНИВИЙ модуль. `DocumentGrid` монтує
 * його з першим відкриттям будь-якого з них і більше не знімає: закриття лишається анімацією Mantine, а закритий
 * діалог поводиться так само, як і до винесення (`closedDialogProbe`).
 */
export interface GridDialogsProps {
  readonly data: TableSliceDto | undefined;
  readonly rounded: readonly RoundedCell[];
  readonly showRounded: boolean;
  readonly onCloseRounded: () => void;
  readonly rejected: readonly PasteRejection[];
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
        {/* T5-04: вступ відповідає причині; права й неоднозначне число не змішуються. */}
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
        <List size="sm">
          {rejected.map((rejection) => (
            <List.Item key={cellKey(rejection.rowKey, rejection.columnCode)}>
              {/* ✎ F13-p229: рядок без підпису (динамічний) — «row N», а не шістнадцятковий ключ (як банер відмови). */}
              {rowDisplayName(data, rejection.rowKey)} ·{' '}
              {data?.columns.find((column) => column.code === rejection.columnCode)?.header ?? rejection.columnCode} —{' '}
              {rejection.reason}
            </List.Item>
          ))}
        </List>
      </Modal>

      {/*
       * ⛔ `AllowWithConfirmation` (`ФВ-2.16`, `#43`). Закриття без кнопки (хрестик, `Esc`, клік поза) — СКАСУВАННЯ:
       * значення ніколи не потрапляло в комірку (`onBeforeEdit` заблокував його синхронно).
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

      {/* ⛔ `ФВ-2.16` для ПАКЕТНИХ правок: один діалог на пакет; закриття без кнопки — пакет не застосовано взагалі. */}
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
