import { Button, Group, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { t } from '@/shared/i18n';
import { requestIssuesTab } from '@/features/documents/notices/useOpenStatus';
import { validationToastOf, type IssuesOutsideRules } from './validationToast';

/**
 * Тост результату «Validate» (b26 validate-vs-issues: узгоджений з Issues — зелений лише коли в Issues немає ні
 * розрахункових проблем, ні обов'язкових комірок; інакше називає їх число й веде в Issues).
 *
 * ✎ b27 route-budget: окремий лінивий чанк — тост з'являється лише після дії користувача («Validate»), тож код
 * показу не лежить у чанку маршруту `DocumentPage`.
 *
 * ⚠ Ключі — літералами (сторож `EndpointCoverageTests` не знає, які рядки йдуть у змінний ключ).
 */
export function showValidationToast(errors: number, warnings: number, outside: IssuesOutsideRules): void {
  const toast = validationToastOf(errors, warnings, outside);
  const params = { count: toast.count, issues: toast.issues };
  const text =
    toast.key === 'document.validationErrors'
      ? t('document.validationErrors', params)
      : toast.key === 'document.validation.errorsIssues'
        ? t('document.validation.errorsIssues', params)
        : toast.key === 'document.validation.issuesErrors'
          ? t('document.validation.issuesErrors', params)
          : toast.key === 'document.validation.issuesWarnings'
            ? t('document.validation.issuesWarnings', params)
            : t('document.validation.clean');

  notifications.show({
    color: toast.color,
    message: toast.offerIssues ? (
      <Group gap="xs" wrap="wrap">
        <Text size="sm" component="span">
          {text}
        </Text>
        <Button variant="subtle" size="xs" onClick={requestIssuesTab}>
          {t('document.notices.showIssues')}
        </Button>
      </Group>
    ) : (
      text
    ),
  });
}
