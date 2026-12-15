import { Button, Group, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { t } from '@/shared/i18n';
import { requestIssuesTab } from '@/features/documents/notices/useOpenStatus';
import type { IssueSummary } from './issues/documentIssuesModel';
import { validationToastFor } from './validationToast';

/**
 * Тост результату «Validate» — з того самого підсумку, що Issues (✎ fx-issues-counters-1215: обидві області названо).
 *
 * ✎ b27 route-budget: окремий лінивий чанк — тост з'являється лише після дії користувача («Validate»), тож код
 * показу не лежить у чанку маршруту `DocumentPage`.
 *
 * ⚠ Ключі — літералами (сторож `EndpointCoverageTests` не знає, які рядки йдуть у змінний ключ).
 */
export function showValidationToast(summary: IssueSummary, sheetName: string): void {
  const toast = validationToastFor(summary, sheetName);
  const text =
    toast.key === 'document.validation.summaryErrors'
      ? t('document.validation.summaryErrors', toast.params)
      : toast.key === 'document.validation.summaryWarnings'
        ? t('document.validation.summaryWarnings', toast.params)
        : t('document.validation.clean');

  notifications.show({
    color: toast.color,
    message: toast.offerIssues ? (
      <Group gap="xs" wrap="wrap" data-validation-toast={toast.key}>
        <Text size="sm" component="span">
          {text}
        </Text>
        <Button variant="subtle" size="xs" onClick={requestIssuesTab}>
          {t('document.notices.showIssues')}
        </Button>
      </Group>
    ) : (
      <span data-validation-toast={toast.key}>{text}</span>
    ),
  });
}
