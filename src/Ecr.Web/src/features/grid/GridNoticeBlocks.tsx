import type { JSX } from 'react';
import { Alert, Button, Group, List, Stack, Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { rowDisplayName } from '@/features/permits/history/rowName';
import type { SplitRefusal } from '@/features/permits/history/splitRefusal';
import { requestCellSplit, type SplitTarget } from '@/features/permits/history/splitRequest';
import { t } from '@/shared/i18n';
import type { PatchNotice } from './patchNotices';
import { SaveErrorReasonsLimit, type RejectedCellReason } from './saveErrors';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the full grid message blocks that appear only after a save failure
 * or a paste with rounding are a LAZY module. The short mark in the message row (`NoticeRow`) and the cell state
 * stay in `DocumentGrid` and appear immediately.
 */

export interface SaveErrorAlertProps {
  readonly text: string;
  readonly data: TableSliceDto | undefined;
  /** Rejection of a month split by permits (✎ (j) j3); `null` — none. */
  readonly splitRefusal: SplitRefusal | null;
  /** Split target without a row/column; `null` — the split is unavailable (no table template). */
  readonly splitTarget: Omit<SplitTarget, 'rowKey' | 'columnCode'> | null;
  readonly reasons: readonly RejectedCellReason[];
  /** Cleared required cells whose saved value can be restored; `null`: none. */
  readonly restore: { readonly label: string; readonly run: () => void } | null;
}

/**
 * ⛔ Q-30x (High): the ONLY place that says WHY it was not saved. The text is exactly what the server named (FR-14.24).
 * ✎ `U-17`: one rejection — one message.
 */
export function SaveErrorAlert({ text, data, splitRefusal, splitTarget, reasons, restore }: SaveErrorAlertProps): JSX.Element {
  return (
    <Alert
      color="statusError"
      title={t('grid.saveError')}
      role="alert"
      {...(restore === null ? {} : { 'data-testid': 'required-kept' })}
    >
      <Text size="sm">{text}</Text>
      {restore !== null && (
        <Button size="xs" variant="subtle" mt="xs" onClick={restore.run}>
          {restore.label}
        </Button>
      )}
      {splitRefusal !== null && splitTarget !== null && (
        // ✎ (j) j3: the refusal names the month cells; each opens its split.
        <Group gap="xs" mt="xs" data-testid="save-error-split">
          {splitRefusal.cells.map((cell) => (
            <Button
              key={`${cell.rowKey}:${cell.columnCode}`}
              size="xs"
              variant="subtle"
              onClick={() => requestCellSplit({ ...splitTarget, rowKey: cell.rowKey, columnCode: cell.columnCode })}
            >
              {t('permits.split.action', {
                column: data?.columns.find((column) => column.code === cell.columnCode)?.header ?? cell.columnCode,
              })}
            </Button>
          ))}
        </Group>
      )}
      {reasons.length > 0 && (
        // ✎ D2: the rule that rejected the write — with a link to the cell (column · row).
        <Stack gap="xs" mt="xs" data-testid="save-error-reasons">
          {reasons.slice(0, SaveErrorReasonsLimit).map((reason) => {
            const header = data?.columns.find((column) => column.code === reason.columnCode)?.header ?? reason.columnCode;
            // ✎ Live pass 10.11: a row without a label (dynamic) — "row N", not a hexadecimal key.
            const known = reason.rowKey.length > 0 && data?.rows.some((candidate) => candidate.rowKey === reason.rowKey);
            const place = known ? `${header} · ${rowDisplayName(data, reason.rowKey)}` : header;

            return (
              <Text size="sm" key={`${reason.rowKey}:${reason.columnCode}:${reason.message}`}>
                {`${place}: ${reason.message}`}
              </Text>
            );
          })}
          {reasons.length > SaveErrorReasonsLimit && <Text size="sm">…</Text>}
        </Stack>
      )}
    </Alert>
  );
}

export interface RoundedNoticeProps {
  readonly count: number;
  readonly onClose: () => void;
  readonly onShow: () => void;
}

/**
 * ⛔ A message, not a confirmation dialog (FR-9.16c): a dialog on every paste from Excel would be closed without reading.
 */
export function RoundedNotice({ count, onClose, onShow }: RoundedNoticeProps): JSX.Element {
  return (
    <Alert
      color="violet"
      title={t('grid.roundedTitle', { count })}
      withCloseButton
      closeButtonLabel={t('common.close')}
      onClose={onClose}
      data-testid="grid-rounded-notice"
    >
      <Group gap="sm">
        <Text size="sm">{t('grid.roundedHint')}</Text>
        <Button variant="subtle" onClick={onShow}>
          {t('grid.roundedShow')}
        </Button>
      </Group>
    </Alert>
  );
}

export interface PatchNoticesAlertProps {
  readonly notices: readonly PatchNotice[];
  readonly onDismiss: () => void;
}

/**
 * ⚠ The same layout as in the "required inputs" block (`Alert`, Mantine
 * `alert` role): the block appears only after a patch with remarks.
 */
export function PatchNoticesAlert({ notices, onDismiss }: PatchNoticesAlertProps): JSX.Element | null {
  if (notices.length === 0) return null;

  const warning = notices.some((notice) => notice.severity === 'Warning');

  return (
    <Alert
      {...(warning ? { color: 'statusWarning' } : {})}
      title={t('grid.patchNoticesTitle', { count: notices.length })}
      withCloseButton
      closeButtonLabel={t('common.close')}
      onClose={onDismiss}
      data-patch-notices={warning ? 'Warning' : 'Info'}
    >
      <List size="sm">
        {notices.map((notice, index) => (
          <List.Item key={`${notice.ruleCode}:${notice.rowKey ?? ''}:${notice.columnCode ?? ''}:${String(index)}`}>
            {notice.message}
          </List.Item>
        ))}
      </List>
    </Alert>
  );
}
