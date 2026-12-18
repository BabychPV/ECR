import type { JSX } from 'react';
import { Alert, Button, Group, List, Stack, Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { rowDisplayName } from '@/features/permits/history/rowName';
import type { SplitRefusal } from '@/features/permits/history/splitModel';
import { requestCellSplit, type SplitTarget } from '@/features/permits/history/splitRequest';
import { t } from '@/shared/i18n';
import type { PatchNotice } from './patchNotices';
import { SaveErrorReasonsLimit, type RejectedCellReason } from './saveErrors';

/*
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`): повні блоки повідомлень сітки, що з'являються лише після збою
 * збереження чи вставки з округленням, — ЛІНИВИЙ модуль. Коротка позначка в рядку повідомлень (`NoticeRow`) і стан
 * комірок лишаються в `DocumentGrid` і з'являються одразу.
 */

export interface SaveErrorAlertProps {
  readonly text: string;
  readonly data: TableSliceDto | undefined;
  /** Відмова розщеплення місяця дозволами (✎ (j) j3); `null` — немає. */
  readonly splitRefusal: SplitRefusal | null;
  /** Ціль розщеплення без рядка/колонки; `null` — розщеплення недоступне (немає шаблону таблиці). */
  readonly splitTarget: Omit<SplitTarget, 'rowKey' | 'columnCode'> | null;
  readonly reasons: readonly RejectedCellReason[];
}

/**
 * ⛔ Q-30x (High): ЄДИНЕ місце, де сказано, ЧОМУ не збереглося. Текст — рівно той, що назвав сервер (ФВ-14.24).
 * ✎ `U-17`: одна відмова — одне повідомлення.
 */
export function SaveErrorAlert({ text, data, splitRefusal, splitTarget, reasons }: SaveErrorAlertProps): JSX.Element {
  return (
    <Alert color="statusError" title={t('grid.saveError')} role="alert">
      <Text size="sm">{text}</Text>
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
        // ✎ D2: правило, що відхилило запис, — з посиланням на комірку (колонка · рядок).
        <Stack gap="xs" mt="xs" data-testid="save-error-reasons">
          {reasons.slice(0, SaveErrorReasonsLimit).map((reason) => {
            const header = data?.columns.find((column) => column.code === reason.columnCode)?.header ?? reason.columnCode;
            // ✎ Живий прохід 10.11: рядок без підпису (динамічний) — «row N», а не шістнадцятковий ключ.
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
 * ⛔ Повідомлення, а не діалог підтвердження (ФВ-9.16c): діалог на кожну вставку з Excel закривали б не читаючи.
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
 * ⚠ Та сама розкладка, що й у блоку «обов'язкові вхідні» (`Alert`, роль
 * `alert` Mantine): блок з'являється лише після патчу з зауваженнями.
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
