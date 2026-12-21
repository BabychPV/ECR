import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { RulesMatrixPanel } from '@/features/notifications/RulesMatrixPanel';
import type { NotificationChannel, NotificationRuleMatrix } from '@/features/notifications/api';
import { testTheme } from '@/test/render';

/**
 * ✎ fx-workflow-mail-silent (16.12): the rule for the mail channel is enabled, but some people have no address — the rules screen
 * says so in words with a number (the server's `mailAudience`). On the live copy nobody had an address, and the screen stayed silent.
 *
 * ⚠ Mirrors: without people lacking mail and without a mail rule there is no warning — otherwise it would become wallpaper.
 */

const Mail: NotificationChannel = {
  id: 3,
  name: 'Mail',
  kind: 'Smtp',
  isEnabled: true,
  hasSecret: false,
  modifiedAt: '2026-12-01T10:00:00Z',
  settings: { recipients: [] },
  transportFromConfiguration: true,
  transportConfigured: true,
};

const Teams: NotificationChannel = { ...Mail, id: 4, name: 'Teams', kind: 'TeamsWebhook', settings: { title: 'x' } };

function serve(matrix: NotificationRuleMatrix, channels: NotificationChannel[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';
      const body = path === '/api/v1/notifications/rules' ? matrix : channels;

      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <RulesMatrixPanel />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const SheetRule = { channelId: 3, eventKind: 'SheetSubmitted', isEnabled: true, minSeverity: 'Info' } as const;

describe('RulesMatrixPanel: users without email', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('warns with the count when a mail rule is on and some users have no email', async () => {
    serve({ eventKinds: ['SheetSubmitted'], rules: [SheetRule], mailAudience: { activeUsers: 12, withoutEmail: 12 } }, [Mail]);
    show();

    const alert = await screen.findByTestId('notification-rules-no-email');
    expect(alert.textContent).toContain('notifications.usersWithoutEmailTitle');
    expect(alert.textContent).toContain('notifications.usersWithoutEmail');
  });

  it.each([
    ['everyone has email', { activeUsers: 12, withoutEmail: 0 }, [SheetRule], [Mail]],
    ['rule targets Teams only', { activeUsers: 12, withoutEmail: 5 }, [{ ...SheetRule, channelId: 4 }], [Mail, Teams]],
  ] as const)('stays silent when %s', async (_name, mailAudience, rules, channels) => {
    serve({ eventKinds: ['SheetSubmitted'], rules: [...rules], mailAudience }, [...channels]);
    show();

    await screen.findByRole('table');
    expect(screen.queryByTestId('notification-rules-no-email')).toBeNull();
  });
});
