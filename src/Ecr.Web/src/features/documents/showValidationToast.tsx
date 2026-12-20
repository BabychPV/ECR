import { Button, Group, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { t } from '@/shared/i18n';
import { requestIssuesTab } from '@/features/documents/notices/useOpenStatus';
import type { IssueSummary } from './issues/documentIssuesModel';
import { validationToastFor } from './validationToast';

/**
 * The "Validate" result toast — from the same summary as Issues (✎ fx-issues-counters-1215: both areas are named).
 *
 * ✎ b27 route-budget: a separate lazy chunk — the toast appears only after a user action ("Validate"), so the display
 * code does not sit in the `DocumentPage` route chunk.
 *
 * ⚠ Keys are literals (the `EndpointCoverageTests` guard does not know which strings go into a variable key).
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
