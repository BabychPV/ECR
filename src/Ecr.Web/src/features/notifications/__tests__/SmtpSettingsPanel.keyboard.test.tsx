import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SmtpSettingsPanel } from '@/features/notifications/SmtpSettingsPanel';
import { testTheme } from '@/test/render';

/**
 * SMTP settings from the keyboard (`ФВ-14.4`, WCAG 2.1.1, 2.4.3): every field is reachable by Tab, and
 * the focus order matches the order on screen — from the server to the probe.
 *
 * ⚠ Buttons unavailable in this state («Зберегти» without changes, «Надіслати тест» without an address) do not take
 * focus — and this is part of the expectation: an unavailable button in the tab order is silent for a screen reader.
 *
 * ⛔ Mutation proof (local, 2026-10-02): `tabIndex={-1}` on the "smtp.testTo" field → red (the field
 * drops out of the order, the eleventh tab step is not it).
 */
const Stored = {
  host: 'smtp.corp.example',
  port: 587,
  encryptionMode: 'StartTls',
  fromAddress: 'ecr@corp.example',
  fromName: 'ECR',
  authMode: 'Password',
  userName: 'mailer',
  hasPassword: true,
  isEnabled: true,
  source: 'database',
  configured: true,
  updatedAt: '2026-10-01T08:00:00Z',
};

afterEach(() => {
  vi.unstubAllGlobals();
});

/** Name of the focused element: field label or button text. */
function focusedName(): string {
  const active = document.activeElement as HTMLElement | null;
  if (active === null || active === document.body) return '<body>';
  const labelled = active.id === '' ? null : document.querySelector(`label[for="${active.id}"]`);

  return (labelled?.textContent ?? active.textContent ?? '').replace(/[⟦⟧]/g, '').trim();
}

describe('SmtpSettingsPanel: порядок табуляції', () => {
  it('Tab проходить усі поля в порядку екрана', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(JSON.stringify(Stored), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    );
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <SmtpSettingsPanel />
        </QueryClientProvider>
      </MantineProvider>,
    );
    await screen.findByDisplayValue('smtp.corp.example');

    const user = userEvent.setup();
    const order: string[] = [];
    for (let step = 0; step < 11; step++) {
      await user.tab();
      order.push(focusedName());
    }

    expect(order).toEqual([
      'smtp.host',
      'smtp.port',
      'smtp.encryption',
      'smtp.from',
      'smtp.fromName',
      'smtp.auth',
      'smtp.user',
      'smtp.password',
      'smtp.clearPassword',
      'smtp.enabled',
      'smtp.testTo',
    ]);
  }, 60_000);
});
