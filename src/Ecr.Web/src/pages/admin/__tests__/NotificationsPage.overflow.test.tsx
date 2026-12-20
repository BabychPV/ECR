import { afterEach, describe, expect, it, vi } from 'vitest';
import { screen, waitFor } from '@testing-library/react';
import { NotificationsPage } from '@/pages/admin/NotificationsPage';
import type {
  NotificationChannel,
  NotificationDeliveryPage,
  NotificationRuleMatrix,
} from '@/features/notifications/api';
import { renderWithQuery } from '@/test/render';

/**
 * `X-19` (together with `X-22` for `/admin/jobs`): the three tables of `/admin/notifications`
 * — channels, the rules matrix, the delivery log — were drawn with a bare Mantine
 * `<Table>` without its own `overflow:auto`. The "event x channel" matrix adds a
 * column for EACH channel (a checkbox + a 120 px `Select`), and already with three channels the
 * row is wider than 1280 px; the delivery log carries unbounded error text in
 * the last column. Without a wrapper the table pushes the PAGE itself apart, and it
 * scrolls horizontally AS A WHOLE — together with the headings above the table
 * (`KIT.md` §6.5: "the page does not scroll horizontally: wide content goes in its own
 * overflow:auto»).
 *
 * ⛔ The mutation proof is structural, by the same technique as
 * `PeriodsPage.badgeOverflow.test.tsx`/`SnapshotsPage.auditPass5.test.tsx`:
 * jsdom does not compute layout, so what is checked is not the overflow itself but what
 * cures it — each of the three tables sits inside `.mantine-ScrollArea-root`,
 * and not bare on the page. Remove `<ScrollArea>` around any of the three
 * tables — the corresponding `expect` in this file fails.
 */

const channel: NotificationChannel = {
  id: 1,
  name: 'Ops mailbox',
  kind: 'Smtp',
  isEnabled: true,
  hasSecret: false,
  modifiedAt: '2026-09-23T10:00:00Z',
  settings: {},
  transportFromConfiguration: true,
  transportConfigured: true,
};

const matrix: NotificationRuleMatrix = {
  eventKinds: ['JobFailed'],
  rules: [],
};

const deliveries: NotificationDeliveryPage = {
  items: [
    {
      id: 1,
      at: '2026-09-23T10:05:00Z',
      eventKind: 'JobFailed',
      eventKey: 'job-1',
      channelId: 1,
      channelName: 'Ops mailbox',
      status: 'Sent',
      error: null,
    },
  ],
  nextCursor: null,
  totalCount: 1,
};

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function mockNonEmptyStand(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path === '/api/v1/notifications/channels') return json([channel]);
        if (path === '/api/v1/notifications/smtp') {
          return json({
            host: 'smtp.corp.example',
            port: 587,
            encryptionMode: 'StartTls',
            fromAddress: 'ecr@corp.example',
            fromName: null,
            authMode: 'None',
            userName: null,
            hasPassword: false,
            isEnabled: true,
            source: 'database',
            configured: true,
            updatedAt: null,
          });
        }
      if (path === '/api/v1/notifications/rules') return json(matrix);
      if (path === '/api/v1/notifications/deliveries') return json(deliveries);

      throw new Error(`Непередбачена адреса: ${path}`);
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('NotificationsPage: жодна з трьох таблиць не гола на сторінці (X-19)', () => {
  it('канали, матриця правил і журнал доставок — кожна у власному ScrollArea', async () => {
    mockNonEmptyStand();
    renderWithQuery(<NotificationsPage />);

    // ⚠ Three independent requests (channels, rules, deliveries) do not resolve in
    // one frame — we wait until all three tables appear, not only the
    // first one that made it.
    const tables = await waitFor(() => {
      const found = screen.getAllByRole('table');
      expect(found).toHaveLength(3);
      return found;
    });

    for (const table of tables) {
      expect(table.closest('.mantine-ScrollArea-root')).not.toBeNull();
    }
  });
});
