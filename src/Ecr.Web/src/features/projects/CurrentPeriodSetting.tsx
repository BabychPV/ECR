import { useState, type JSX } from 'react';
import { Button, Group, Modal, Select, Stack, Text, Textarea } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { PeriodCalendarDto } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { projectsQuery } from './allProjects';
import { SettingRow } from './SettingRow';

// ⚠ Straight from the schema: `api/types.ts` is a shared file.
type CurrentPeriodSettingDto = components['schemas']['CurrentPeriodSettingDto'];
type CurrentPeriodSettingRequest = components['schemas']['CurrentPeriodSettingRequest'];

/** Cache key of the project's "current period" setting. */
export const currentPeriodSettingKey = (projectId: number): readonly unknown[] => [
  'projects',
  projectId,
  'current-period-setting',
];

/**
 * ✎ UAT project-settings: explanation of the automatic mode. The server picks the earliest OPEN month (otherwise the
 * latest grace one) — not the month of today's date. If the chosen month differs from today's (a monthly
 * calendar), the text names today's month and the reason; if none is open — it says so.
 */
export function automaticExplanation(
  automaticKey: number | null,
  periodKind: string | undefined,
  label: (key: number | null) => string,
  now: Date,
): string {
  if (automaticKey === null) return t('projectSettings.autoNone');
  const todayKey = now.getFullYear() * 100 + now.getMonth() + 1;
  const monthly = periodKind === undefined || periodKind === 'Monthly';
  if (!monthly || automaticKey === todayKey) return t('projectSettings.autoIs', { period: label(automaticKey) });

  return t(automaticKey < todayKey ? 'projectSettings.autoIsEarlier' : 'projectSettings.autoIsLater', {
    period: label(automaticKey),
    today: label(todayKey),
  });
}

/**
 * ✎ Period clarity (human 07.11, item c): the current period — in project settings, with a visible MODE:
 * "Automatic by date" or "Pinned to <month>" (with a reason), actions "Pin…" and "Back to automatic".
 *
 * ⛔ `CurrentPeriod` is a UI hint, NOT an access rule (`D-77`): pinning neither opens nor closes
 * a month. The pin reason is mandatory — a month later "why are we still on January" must have an answer.
 *
 * ⚠ `canConfigure` — the `Period.Configure` right and the Manage grant on the project (F-19), as in the old place (Periods):
 * without them the actions are not shown, and the server would refuse anyway.
 */
export function CurrentPeriodSetting({
  projectId,
  calendar,
  canConfigure,
}: {
  readonly projectId: number;
  readonly calendar: PeriodCalendarDto | undefined;
  readonly canConfigure: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [pinning, setPinning] = useState(false);
  const [pinPeriodId, setPinPeriodId] = useState<string | null>(null);
  const [reason, setReason] = useState('');

  const setting = useQuery({
    queryKey: currentPeriodSettingKey(projectId),
    queryFn: () => apiFetch<CurrentPeriodSettingDto>(`/api/v1/projects/${String(projectId)}/settings/current-period`),
  });

  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: currentPeriodSettingKey(projectId) });
    await queryClient.invalidateQueries({ queryKey: ['periods', projectId] });
    await queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
  };

  const pin = useMutation({
    mutationFn: (target: { periodId: number; reason: string }) =>
      apiFetch<CurrentPeriodSettingDto>(`/api/v1/projects/${String(projectId)}/settings/current-period`, {
        method: 'PUT',
        body: JSON.stringify({
          mode: 'Pinned',
          pinnedPeriodId: target.periodId,
          reason: target.reason,
        } satisfies CurrentPeriodSettingRequest),
      }),
    onSuccess: async () => {
      await refresh();
      setPinning(false);
      showDone(t('periods.pinned'));
    },
    onError: showApiError,
  });

  const backToAuto = useMutation({
    mutationFn: () =>
      apiFetch<CurrentPeriodSettingDto>(`/api/v1/projects/${String(projectId)}/settings/current-period/pin`, {
        method: 'DELETE',
      }),
    onSuccess: async () => {
      await refresh();
      showDone(t('projectSettings.backedToAuto'));
    },
    onError: showApiError,
  });

  // ФВ-14.26: the spinner is delayed, not on every fast request.
  const pinLoading = usePendingLoading(pin.isPending);
  const backLoading = usePendingLoading(backToAuto.isPending);

  const label = (key: number | null): string =>
    key === null ? t('projectSettings.noCurrent') : formatPeriodKey(key, calendar?.periodKind) || String(key);

  const openPin = (): void => {
    // ⚠ Reset on opening: the reason of the previous pin must not sign the new one.
    setPinPeriodId(null);
    setReason('');
    setPinning(true);
  };

  if (setting.error !== null) {
    return <ErrorAlert error={setting.error} onRetry={() => void setting.refetch()} />;
  }

  const data = setting.data;
  const pinned = data?.mode === 'Pinned';

  return (
    <>
      {data !== undefined && (
        <SettingRow
          id="current-period"
          label={t('projectSettings.currentPeriod')}
          help={t('projectSettings.pinActionDesc')}
          value={label(data.currentPeriodKey)}
          sub={pinned && data.pinnedReason !== null ? t('projectSettings.pinnedReason', { reason: data.pinnedReason }) : null}
          status={
            pinned
              ? t('projectSettings.modePinned', { period: label(data.currentPeriodKey) })
              : t('projectSettings.modeAuto')
          }
          statusColor={pinned ? 'statusWarning' : undefined}
          statusAttr={{ 'data-current-period-badge': '' }}
          rowAttr={{ 'data-current-period-mode': data.mode }}
          action={canConfigure ? { name: t('projectSettings.pinAction'), onClick: openPin } : null}
        />
      )}

      <Modal opened={pinning} onClose={() => setPinning(false)} title={t('periods.pin')}>
        <Stack gap="xs">
          <Text size="sm" c="dimmed">
            {t('projectSettings.pinActionDesc')}
          </Text>
          {/*
           * ✎ UAT project-settings (human 08.11: "By date it would be January 2026" in November): the automatic
           * period is NOT the month of today's date but the earliest open one (`PeriodStateCalculator.SelectCurrentPeriod`,
           * D-77). The text says so, and when it differs from today's month — explains why. ✎ 18.12: the explanation
           * is here, in the dialog, not on the page.
           */}
          {data !== undefined && (
            <Text size="xs" c="dimmed" data-current-period-explain="">
              {automaticExplanation(data.automaticPeriodKey, calendar?.periodKind, label, new Date())}
            </Text>
          )}
          <Select
            required
            label={t('projectSettings.pinPeriod')}
            data={(calendar?.periods ?? []).map((period) => ({
              value: String(period.id),
              label: label(period.periodKey),
            }))}
            value={pinPeriodId}
            onChange={setPinPeriodId}
            data-autofocus
          />
          <Textarea
            required
            label={t('workflow.reason')}
            description={t('periods.pinHint')}
            value={reason}
            onChange={(event) => setReason(event.currentTarget.value)}
            minRows={2}
            autosize
          />
          <Group justify="space-between" mt="md">
            {pinned ? (
              <Button
                variant="default"
                loading={backLoading}
                disabled={backToAuto.isPending}
                onClick={() => {
                  if (!pinning || backToAuto.isPending) return;
                  backToAuto.mutate(undefined, { onSuccess: () => setPinning(false) });
                }}
              >
                {t('projectSettings.backToAuto')}
              </Button>
            ) : (
              <span />
            )}
            <Group>
              <Button variant="default" onClick={() => setPinning(false)}>
                {t('common.cancel')}
              </Button>
              <Button
                disabled={pinPeriodId === null || reason.trim().length === 0 || pin.isPending}
                loading={pinLoading}
                onClick={() => {
                  // ⛔ B145b: a closing dialog (still ~200 ms in the DOM, same period and reason) and a request in
                  // flight do not pin a second time — probe: a second click sent a second `PUT` with the same body.
                  if (!pinning || pin.isPending) return;
                  if (pinPeriodId !== null) pin.mutate({ periodId: Number(pinPeriodId), reason: reason.trim() });
                }}
              >
                {t('periods.pin')}
              </Button>
            </Group>
          </Group>
        </Stack>
      </Modal>
    </>
  );
}
