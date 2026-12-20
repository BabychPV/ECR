import { notifications } from '@mantine/notifications';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps, showDone } from '@/shared/ui/notify';

type NotificationTestResult = components['schemas']['NotificationTestResult'];

/**
 * Summary of a channel or SMTP probe (`D-263`): success - a confirmation, refusal - a category from the catalog.
 *
 * ⛔ Not `showApiError(new Error(...))`: it shows only `EcrApiError`, and reduces any other exception
 * to a bare "Error" - the transport refusal category (`notifications.test.smtp.dns` …)
 * was lost exactly where the person expected it.
 *
 * ⚠ The server's raw `error` (the transport exception text, untranslated) does not go to the screen: the category
 * is unknown - a generic "the channel rejected it".
 */
export function showProbeResult(result: NotificationTestResult): void {
  if (result.ok) {
    showDone(t('notifications.testOk'));
    return;
  }

  const key = result.messageKey ?? null;
  notifications.show({
    color: 'statusError',
    message: key === null ? t('notifications.testFailed') : t(key),
    closeButtonProps: notificationCloseButtonProps,
  });
}
