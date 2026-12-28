import type { JSX } from 'react';
import { Badge, Button, Skeleton, Table, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { keptRead } from '@/shared/ui/keptRead';
import { listValidationRules, validationRulesKey } from './validationRuleApi';

/**
 * Existing table validation rules — with a delete button on each (X-15).
 *
 * ⛔ Before this the dialog deleted a rule by a CODE entered in a text field: no route
 * returned the rule list, and a person had to remember a code that the screen
 * never showed. The deletion itself is confirmed by the caller (`ConfirmModal`).
 *
 * ⚠ The branch order is the same as in `AsyncBoundary`: `error` → `isPending` →
 * data; an empty list is a separate sentence, not an empty table.
 */
export function ValidationRuleList({
  templateVersionId,
  tableDefId,
  disabled,
  deletingCode,
  onDelete,
}: {
  templateVersionId: number;
  tableDefId: number;
  disabled: boolean;

  /** The code of the rule being deleted now; `null` — none. */
  deletingCode: string | null;
  onDelete: (code: string) => void;
}): JSX.Element {
  const rules = useQuery({
    queryKey: validationRulesKey(templateVersionId, tableDefId),
    queryFn: () => listValidationRules(templateVersionId, tableDefId),
  });

  const { lost, notice } = keptRead(rules);
  if (lost !== null) return lost;

  if (rules.data === undefined) {
    return <Skeleton height={80} radius="sm" data-validation-rules="pending" />;
  }

  if (rules.data.length === 0) {
    return (
      <>
        {notice}
        <Text size="sm" c="dimmed" data-validation-rules="empty">
          {t('validationRules.empty')}
        </Text>
      </>
    );
  }

  return (
    <>
    {notice}
    <Table striped withTableBorder data-validation-rules="list">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>{t('validationRules.code')}</Table.Th>
          <Table.Th>{t('validationRules.expression')}</Table.Th>
          <Table.Th />
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {rules.data.map((rule) => (
          <Table.Tr key={rule.id}>
            <Table.Td>
              {rule.code}
              {!rule.isActive && (
                <Badge ml="xs" size="xs" variant="outline">
                  {t('validationRules.inactive')}
                </Badge>
              )}
            </Table.Td>
            <Table.Td>
              <Text size="xs" ff="monospace">
                {rule.expression}
              </Text>
            </Table.Td>
            <Table.Td>
              <Button
                size="xs"
                variant="subtle"
                color="statusError"
                disabled={disabled}
                loading={deletingCode === rule.code}
                aria-label={t('validationRules.deleteNamed', { code: rule.code })}
                onClick={() => onDelete(rule.code)}
              >
                {t('validationRules.delete')}
              </Button>
            </Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </Table>
    </>
  );
}
