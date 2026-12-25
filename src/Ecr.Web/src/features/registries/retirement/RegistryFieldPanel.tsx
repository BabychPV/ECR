import { useState, type JSX } from 'react';
import { Alert, Button, Skeleton, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { RegistryUsageList } from '@/features/registries/RegistryUsage';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { DetailDrawer, useDetailPanel } from '@/shared/ui/DetailDrawer';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DisabledReason } from '@/shared/ui/FormModal';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { Timestamp } from '@/shared/ui/Timestamp';
import { bringBackRegistryField, registryFieldUsage, retireRegistryField } from './api';

type RegistryFieldDto = components['schemas']['RegistryFieldDto'];

/** `?panel=` value of the panel of one field. */
export function fieldPanelId(fieldCode: string): string {
  return `field-${fieldCode}`;
}

/**
 * The panel of a published field: who uses it, why it cannot be retired, retire and bring back.
 *
 * ⛔ A failed read is an error, never «nothing uses it»: the button would then offer what the server refuses.
 *
 * @param blocked Why the action is unavailable here (no right, unsaved changes of the page) or `null`.
 */
export function RegistryFieldPanel({
  code,
  fields,
  blocked,
}: {
  readonly code: string;
  readonly fields: readonly RegistryFieldDto[];
  readonly blocked: string | null;
}): JSX.Element | null {
  const [panel] = useDetailPanel();
  const field = fields.find((item) => fieldPanelId(item.code) === panel);

  return field === undefined ? null : <FieldDrawer key={field.id} code={code} field={field} blocked={blocked} />;
}

function FieldDrawer({
  code,
  field,
  blocked,
}: {
  readonly code: string;
  readonly field: RegistryFieldDto;
  readonly blocked: string | null;
}): JSX.Element {
  const client = useQueryClient();
  const [asking, setAsking] = useState(false);
  const usageKey = ['registries', 'fieldUsage', code, field.code] as const;
  const usage = useQuery({ queryKey: usageKey, queryFn: () => registryFieldUsage(code, field.code) });
  const retired = field.isRetired === true;

  const change = useMutation({
    // The refusal is shown in the panel.
    meta: { handled: true },
    mutationFn: (reason: string) =>
      (retired ? bringBackRegistryField : retireRegistryField)(code, field.code, reason, usage.data?.definitionVersion ?? 0),
    // Also after a refusal: the reasons and the version of the definition may have changed since the panel was opened.
    onSettled: () => {
      setAsking(false);
      return Promise.all(
        [usageKey, queryKeys.registries.definition(code), queryKeys.registries.list(), queryKeys.registries.history(code)].map(
          (queryKey) => client.invalidateQueries({ queryKey }),
        ),
      );
    },
  });

  const changing = usePendingLoading(change.isPending);
  const refusals = retired ? [] : (usage.data?.refusals ?? []);
  const action = t(retired ? 'registries.fieldPanel.bringBack' : 'registries.fieldPanel.retire');

  return (
    <DetailDrawer
      panelId={fieldPanelId(field.code)}
      title={localized(field.nameL10n) || field.code}
      subtitle={field.code}
      closeLabel={t('common.close')}
      closeOnEscape={!asking}
      footer={
        <DisabledReason reason={blocked}>
          <Button
            {...(retired ? { variant: 'default' } : { variant: 'filled', color: 'statusError' })}
            disabled={blocked !== null || usage.data === undefined || refusals.length > 0}
            loading={changing}
            onClick={() => setAsking(true)}
          >
            {action}
          </Button>
        </DisabledReason>
      }
    >
      {change.error !== null && <ErrorAlert error={change.error} />}
      {usage.error !== null && <ErrorAlert error={usage.error} onRetry={() => void usage.refetch()} />}
      {(change.isPending || (usage.error === null && usage.isPending)) && (
        <Text size="sm" role="status">
          {t('registries.fieldPanel.checking')}
        </Text>
      )}
      {usage.error === null && usage.isPending && <Skeleton height={120} radius="sm" />}

      {usage.data !== undefined && (
        <Stack gap="sm">
          {usage.data.retiredAt !== null && (
            <Text size="sm">
              {t('registries.fieldPanel.retiredOn')} <Timestamp value={usage.data.retiredAt} />
            </Text>
          )}
          <Text size="sm">{t('registries.fieldPanel.entries', { count: usage.data.entriesWithValue })}</Text>
          <Text size="sm" fw={600}>
            {t('registries.fieldPanel.usedBy')}
          </Text>
          <RegistryUsageList usage={{ items: usage.data.uses, total: usage.data.uses.length }} />
          {!retired && usage.data.uses.some((use) => use.kind === 'reportDataset') && (
            <Alert color="yellow">{t('registries.fieldPanel.reports')}</Alert>
          )}
          {refusals.map((refusal) => (
            <Alert key={`${refusal.messageKey}:${JSON.stringify(refusal.params)}`} color="yellow">
              {t(refusal.messageKey, refusal.params)}
            </Alert>
          ))}
          <Text size="sm" c="dimmed">
            {t(retired ? 'registries.fieldPanel.bringBackEffect' : 'registries.fieldPanel.effect')}
            {!retired && field.isRequired ? ` ${t('registries.fieldPanel.required')}` : ''}
          </Text>
        </Stack>
      )}

      <ReasonModal
        opened={asking}
        title={action}
        label={t('registries.fieldPanel.reason')}
        confirmLabel={action}
        isPending={change.isPending}
        onConfirm={(reason) => change.mutate(reason)}
        onClose={() => setAsking(false)}
      />
    </DetailDrawer>
  );
}
