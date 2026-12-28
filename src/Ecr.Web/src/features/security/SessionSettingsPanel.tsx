import { useState, type JSX } from 'react';
import { Button, Group, NumberInput, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import type { SessionSettingsInput, SessionSettingsView } from '@/api/types';
import { MeQueryKey } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/** Query key for the session settings. */
export const SessionSettingsQueryKey = ['security', 'session-settings'] as const;

const SessionSettingsPath = '/api/v1/security/session-settings';

/**
 * The "Session" tab of the security screen (D-471): sign-out after N minutes of inactivity.
 *
 * ⚠ The bounds come from the server (`min`/`max`), not written here: the e2e stand lowers the minimum by configuration, and
 * a field that refuses where the server accepts would be a second implementation of the rule.
 *
 * ⚠ After saving — a `/me` refetch: THIS tab's clock takes the bound from there and switches to the new one at once.
 * Other tabs and other people get it with their next `/me`, and the server applies it to all sessions itself.
 */
export function SessionSettingsPanel({ canManage }: { canManage: boolean }): JSX.Element {
  const queryClient = useQueryClient();
  const settings = useQuery({
    queryKey: SessionSettingsQueryKey,
    queryFn: () => apiFetch<SessionSettingsView>(SessionSettingsPath),
  });

  return (
    <AsyncBoundary<SessionSettingsView>
      isPending={settings.isPending}
      error={settings.error}
      data={settings.data}
      skeleton="table"
      onRetry={() => void settings.refetch()}
    >
      {(view) => (
        // ⚠ `key` — so a saved (or foreign) value from the server resets the field draft without an effect.
        <SessionSettingsForm
          key={`${String(view.idleTimeoutMinutes)}:${String(view.technicalLogRetentionDays)}:${String(view.auditRetentionMonths)}`}
          view={view}
          canManage={canManage}
          readFailed={settings.isError}
          onSaved={async (saved) => {
            queryClient.setQueryData(SessionSettingsQueryKey, saved);
            await queryClient.invalidateQueries({ queryKey: MeQueryKey });
          }}
        />
      )}
    </AsyncBoundary>
  );
}

function SessionSettingsForm({
  view,
  canManage,
  readFailed,
  onSaved,
}: {
  view: SessionSettingsView;
  canManage: boolean;
  /** F322: the server keeps no version of these settings, so what was not read again could be written over unseen. */
  readFailed: boolean;
  onSaved: (saved: SessionSettingsView) => Promise<void>;
}): JSX.Element {
  const [value, setValue] = useState<number | string>(view.idleTimeoutMinutes);
  // PSS-24: login attempt retention period — on the same screen, with the same right and saving.
  const [retentionValue, setRetentionValue] = useState<number | string>(view.technicalLogRetentionDays);

  const [auditValue, setAuditValue] = useState<number | string>(view.auditRetentionMonths);

  const minutes = typeof value === 'number' ? value : Number.NaN;
  const idleValid =
    Number.isInteger(minutes) && minutes >= view.minIdleTimeoutMinutes && minutes <= view.maxIdleTimeoutMinutes;
  const retentionDays = typeof retentionValue === 'number' ? retentionValue : Number.NaN;
  const retentionValid =
    Number.isInteger(retentionDays) &&
    retentionDays >= view.minTechnicalLogRetentionDays &&
    retentionDays <= view.maxTechnicalLogRetentionDays;
  const auditMonths = typeof auditValue === 'number' ? auditValue : Number.NaN;
  const auditValid =
    Number.isInteger(auditMonths) &&
    auditMonths >= view.minAuditRetentionMonths &&
    auditMonths <= view.maxAuditRetentionMonths;
  const valid = idleValid && retentionValid && auditValid;
  const changed =
    minutes !== view.idleTimeoutMinutes ||
    retentionDays !== view.technicalLogRetentionDays ||
    auditMonths !== view.auditRetentionMonths;

  const save = useMutation({
    mutationFn: (input: SessionSettingsInput) =>
      apiFetch<SessionSettingsView>(SessionSettingsPath, {
        method: 'PUT',
        body: JSON.stringify(input),
      }),
    onSuccess: async (saved) => {
      await onSaved(saved);
      // PSS-24: a separate message about retention periods — they delete data, not merely change session behaviour.
      const idleChanged = saved.idleTimeoutMinutes !== view.idleTimeoutMinutes;
      const retentionChanged =
        saved.technicalLogRetentionDays !== view.technicalLogRetentionDays ||
        saved.auditRetentionMonths !== view.auditRetentionMonths;
      if (idleChanged) showDone(t('security.session.saved', { minutes: saved.idleTimeoutMinutes }));
      if (retentionChanged) showDone(t('security.session.retentionSaved'));
    },
    onError: showApiError,
  });
  // FR-14.26: spinner — only when saving is really in progress, not from the first frame.
  const saving = usePendingLoading(save.isPending);

  const hint = t('security.session.idleHint', {
    min: view.minIdleTimeoutMinutes,
    max: view.maxIdleTimeoutMinutes,
    default: view.defaultIdleTimeoutMinutes,
  });
  const auditHint = t('security.session.auditHint', {
    min: view.minAuditRetentionMonths,
    max: view.maxAuditRetentionMonths,
    default: view.defaultAuditRetentionMonths,
  });
  const retentionHint = t('security.session.retentionHint', {
    min: view.minTechnicalLogRetentionDays,
    max: view.maxTechnicalLogRetentionDays,
    default: view.defaultTechnicalLogRetentionDays,
  });

  return (
    <form
      data-testid="session-settings"
      onSubmit={(event) => {
        event.preventDefault();
        if (valid) {
          save.mutate({
            idleTimeoutMinutes: minutes,
            technicalLogRetentionDays: retentionDays,
            auditRetentionMonths: auditMonths,
          });
        }
      }}
    >
      <Stack gap="sm" maw={420}>
        <NumberInput
          label={t('security.session.idleLabel')}
          description={hint}
          value={value}
          onChange={setValue}
          min={view.minIdleTimeoutMinutes}
          max={view.maxIdleTimeoutMinutes}
          step={5}
          allowDecimal={false}
          allowNegative={false}
          clampBehavior="none"
          disabled={!canManage}
          error={value !== '' && !idleValid ? hint : undefined}
          suffix={` ${t('security.session.minutesSuffix')}`}
        />
        <Text size="sm" c="dimmed">
          {t('security.session.idleExplain')}
        </Text>
        {/* PSS-24: retention periods — a separate section: they delete data, not change session behaviour. */}
        <Text fw={600} mt="md" data-testid="retention-heading">
          {t('security.session.retentionSection')}
        </Text>
        <Text size="sm" c="statusWarning" data-testid="retention-warning">
          {t('security.session.retentionWarning')}
        </Text>
        <NumberInput
          data-testid="technical-log-retention"
          label={t('security.session.retentionLabel')}
          description={retentionHint}
          value={retentionValue}
          onChange={setRetentionValue}
          min={view.minTechnicalLogRetentionDays}
          max={view.maxTechnicalLogRetentionDays}
          step={30}
          allowDecimal={false}
          allowNegative={false}
          clampBehavior="none"
          disabled={!canManage}
          error={retentionValue !== '' && !retentionValid ? retentionHint : undefined}
          suffix={` ${t('security.session.daysSuffix')}`}
        />
        <Text size="sm" c="dimmed">
          {t('security.session.retentionExplain')}
        </Text>
        <NumberInput
          data-testid="audit-retention"
          label={t('security.session.auditLabel')}
          description={auditHint}
          value={auditValue}
          onChange={setAuditValue}
          min={view.minAuditRetentionMonths}
          max={view.maxAuditRetentionMonths}
          step={12}
          allowDecimal={false}
          allowNegative={false}
          clampBehavior="none"
          disabled={!canManage}
          error={auditValue !== '' && !auditValid ? auditHint : undefined}
          suffix={` ${t('security.session.monthsSuffix')}`}
        />
        <Text size="sm" c="dimmed">
          {t('security.session.auditExplain')}
        </Text>
        {canManage && (
          <Group>
            <Button type="submit" loading={saving} disabled={!valid || !changed || readFailed}>
              {t('security.session.save')}
            </Button>
          </Group>
        )}
      </Stack>
    </form>
  );
}
