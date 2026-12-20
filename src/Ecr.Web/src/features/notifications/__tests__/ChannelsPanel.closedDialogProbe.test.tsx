import { afterEach, describe, it, vi } from 'vitest';
import { fireEvent, screen, within } from '@testing-library/react';
import { ChannelsPanel } from '@/features/notifications/ChannelsPanel';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149, group "null protection in the handler": the channel form (`draft`) and the webhook URL replacement (`secretFor`) that
 * have closed (still in the DOM) or are still waiting for the channel list to be re-read do not send the write a second time.
 *
 * Probe (real panel, `keepMountedModalsTheme`, the write held by the test, the re-read - a gate):
 * - New channel - windows 1-2: `if (save.isPending) return` (the `usePendingLoading` spinner is still off); window 3:
 *   the dialog body lives only while `draft !== null` - the button is detached. CLOSED, one `POST …/channels`.
 * - Set webhook - the same with `saveSecret.isPending` and `secretFor !== null`. CLOSED, one `PUT …/channels/2/secret`.
 */

const channels = [
  {
    id: 2,
    name: 'Duty channel',
    kind: 'TeamsWebhook',
    isEnabled: true,
    hasSecret: false,
    modifiedAt: '2026-09-02T10:00:00Z',
    settings: { title: 'ECR' },
    transportFromConfiguration: false,
  },
];

function read(url: string): unknown {
  if (url.endsWith('/api/v1/notifications/channels')) return channels;
  if (url.endsWith('/api/v1/me')) {
    return {
      userId: 1,
      userName: 'admin',
      language: 'en',
      permissions: ['System.ManageNotifications'],
      isSimulation: false,
      denies: [],
      grants: {},
      mustChangePassword: false,
      simulatedForUserId: null,
    };
  }

  return [];
}

const isOpen = (): boolean => screen.queryByRole('dialog') !== null;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: ChannelsPanel — один запис на відкриття діалогу', () => {
  it('New channel: один POST /notifications/channels у всіх трьох вікнах', async () => {
    const server = holdWrites({ read, write: () => ({ body: { ...channels[0], id: 5, name: 'Ops' } }) });
    const gate = gateReads();
    renderKeepMounted(<ChannelsPanel />);

    fireEvent.click(await screen.findByRole('button', { name: /notifications\.addChannel/ }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText(/notifications\.channelName/), { target: { value: 'Ops' } });
    const save = within(dialog).getByRole('button', { name: '⟦common.save⟧' });

    await probeThreeWindows({
      server,
      gate,
      button: () => save,
      isOpen,
      expected: ['POST /api/v1/notifications/channels'],
      awaitedRead: '/api/v1/notifications/channels',
      afterClose: 'detached',
    });
  });

  it('Set webhook: один PUT …/channels/2/secret у всіх трьох вікнах', async () => {
    const server = holdWrites({ read, write: () => ({ body: { ...channels[0], hasSecret: true } }) });
    const gate = gateReads();
    renderKeepMounted(<ChannelsPanel />);

    fireEvent.click(await screen.findByRole('button', { name: '⟦notifications.setWebhook⟧' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText(/notifications\.webhookUrl/), {
      target: { value: 'https://example.webhook.office.com/hook' },
    });
    const save = within(dialog).getByRole('button', { name: '⟦common.save⟧' });

    await probeThreeWindows({
      server,
      gate,
      button: () => save,
      isOpen,
      expected: ['PUT /api/v1/notifications/channels/2/secret'],
      awaitedRead: '/api/v1/notifications/channels',
      afterClose: 'detached',
    });
  });
});
