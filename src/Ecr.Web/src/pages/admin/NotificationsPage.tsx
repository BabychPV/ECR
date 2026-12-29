import { Suspense, type JSX } from 'react';
import { Skeleton, Stack, Title } from '@mantine/core';
import { ChannelsPanel } from '@/features/notifications/ChannelsPanel';
import { DeliveriesPanel } from '@/features/notifications/DeliveriesPanel';
import { RulesMatrixPanel } from '@/features/notifications/RulesMatrixPanel';
import { t } from '@/shared/i18n';
import { lazyPart } from '@/shared/ui/lazyPart';
import { PageHeader } from '@/shared/ui/PageHeader';

/**
 * ⚠ SMTP settings are a LAZY chunk: a form with a dozen fields is needed once per deployment, and
 * NotificationsPage sits near the route budget ceiling (D-132).
 */
const loadSmtpSettingsPanel = () => import('@/features/notifications/SmtpSettingsPanel');
const SmtpSettingsPanel = lazyPart(async () => ({ default: (await loadSmtpSettingsPanel()).SmtpSettingsPanel }));

/**
 * ⚠ Message templates (`CL-6`) are also a LAZY chunk, for the same reason: edited rarely, and the route
 * sits near the budget ceiling (D-132). There are no modals in the panel — focus is not moved anywhere.
 */
const loadNotificationTemplatesPanel = () => import('@/features/notifications/NotificationTemplatesPanel');
const NotificationTemplatesPanel = lazyPart(async () => ({
  default: (await loadNotificationTemplatesPanel()).NotificationTemplatesPanel,
}));

/**
 * Notifications (`BE-33`, decision 2.3 of directive no. 15): channels, "event ×
 * channel" rules and the delivery log.
 *
 * ⛔ One screen, not three: all three answer one question — "why did I
 * (not) receive the message". A channel without a secret, a disabled rule and a delivery
 * refusal are three different answers to it, and scattered across tabs they would
 * force looking for the cause in three places.
 *
 * ⚠ The block order is causal, not by importance: the channel exists → the rule
 * decides when to send through it → the log says what came of it. A person arrives
 * here with the question "why did I (not) receive the message" and follows this same path.
 */
export function NotificationsPage(): JSX.Element {
  return (
    <Stack gap="lg">
      <PageHeader title={t('notifications.title')} />

      <Suspense fallback={<Skeleton height={160} radius="sm" />}>
        <SmtpSettingsPanel />
      </Suspense>

      <ChannelsPanel />

      {/*
        ⚠ `RulesMatrixPanel` deliberately does not draw its own heading
        (`RulesMatrixPanel.tsx`, comment above the table's `aria-label`): a separate
        `<Title>` inside the block broke `heading-order`, so the level
        is set by the page — exactly as `ChannelsPanel` draws its own
        (`order={2} size="h5"`), so the two blocks stay adjacent headings
        of the same level, not one heading and one without it.

        ⛔ Without this heading an empty stand (zero channels yet) showed two
        IDENTICAL text blocks ("no channels") in a row with no heading
        between them — one from `ChannelsPanel`, the other from `RulesMatrixPanel`, and
        it read as a broken duplicate, not as two different sections.
      */}
      <Title order={2} size="h5">
        {t('notifications.rules')}
      </Title>

      <RulesMatrixPanel />

      {/* What exactly is sent on an event and to whom — after the rules, because recipients are derived from them. */}
      <Suspense fallback={<Skeleton height={160} radius="sm" />}>
        <NotificationTemplatesPanel />
      </Suspense>

      <DeliveriesPanel />
    </Stack>
  );
}
