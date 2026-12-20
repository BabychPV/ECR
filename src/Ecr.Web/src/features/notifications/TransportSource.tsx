import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { NotificationChannel } from './api';

/**
 * Where the mail channel takes its transport from and whether it has anything to deliver with — exactly
 * as the server said.
 *
 * ⛔ The server returns TWO independent flags:
 *   - `transportFromConfiguration` (`c3652cee`) — where the transport comes from: for mail
 *     always `true` (server, port, TLS, sender are taken from the process
 *     configuration, not from channel fields);
 *   - `transportConfigured` (`208fb92e`) — whether the channel has anything to deliver WITH: for
 *     mail — whether the process SMTP transport is configured (`Smtp:Host` is not
 *     empty), for Teams — the same as `hasSecret`.
 * There is no transport value (host, port, TLS, sender) in the response
 * at all. So there is no "smtp.corp:587" here either: such a string would be invented
 * by the client, not taken from the server.
 *
 * ⚠ Previously the warning was shown on `transportFromConfiguration === false`
 * — but the server never returns that VALUE for mail (it is always `true`),
 * so the warning was dead code: no server response
 * ever turned it on. `transportConfigured` is the flag about exactly this: whether the transport
 * itself is configured, regardless of where it comes from (always from configuration).
 *
 * ⚠ The two flags are independent and can be on screen TOGETHER: the channel takes its transport
 * from the application settings (`transportFromConfiguration: true`) and at the same time
 * does not have it configured (`transportConfigured: false`, empty
 * `Smtp:Host`) — both lines are then shown at once, because both facts
 * are true.
 *
 * ⚠ The strings already exist in the catalog (`smtpTransportHint`, `test.smtpNotConfigured`):
 * they say exactly this, and a new key without a string in `09-seed.sql` turns
 * `EndpointCoverageTests` and the `a11y` gate red (the screen would show `⟦…⟧`).
 *
 * ⚠ Nothing for Teams here: the warning about a missing webhook address is already given by
 * the neighbouring column (`notifications.webhookMissing`, `ChannelsPanel.tsx`) —
 * exactly the same flag (`transportConfigured === hasSecret` for Teams), and
 * duplicating it here would mean two warnings about one fact.
 */
export function TransportSource({
  channel,
}: {
  readonly channel: Pick<NotificationChannel, 'kind' | 'transportFromConfiguration' | 'transportConfigured'>;
}): JSX.Element | null {
  if (channel.kind !== 'Smtp') return null;

  const hint = channel.transportFromConfiguration && (
    <Text size="sm" c="dimmed" data-transport="configuration">
      {t('notifications.smtpTransportHint')}
    </Text>
  );

  const warning = !channel.transportConfigured && (
    <Text size="sm" fw={600} c="statusWarning" data-transport="missing">
      {t('notifications.test.smtpNotConfigured')}
    </Text>
  );

  if (!hint && !warning) return null;

  return (
    <>
      {hint || null}
      {warning || null}
    </>
  );
}
