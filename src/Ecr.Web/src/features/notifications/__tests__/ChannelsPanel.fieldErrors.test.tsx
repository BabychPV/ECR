import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ChannelsPanel } from '@/features/notifications/ChannelsPanel';
import { testTheme } from '@/test/render';

/**
 * C-05 (tester 06.12) and review b3716df70: a channel save failure — under the field the server named; a failure WITHOUT
 * a known field — as a line above the form, not under an arbitrary "Name" field.
 */

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

function mockServer(refusal: Record<string, unknown>): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      if (path.endsWith('/api/v1/notifications/channels') && (init?.method ?? 'GET') === 'POST') {
        return json({ title: 'Refused', status: 422, errorCode: 'ECR-REQ-0422', correlationId: 'c-1', ...refusal }, 422);
      }
      if (path.endsWith('/api/v1/notifications/channels')) return json([]);
      if (path.endsWith('/me')) return json({ userName: 'admin', permissions: [], roles: [] });

      return json([]);
    }),
  );
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <ChannelsPanel />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function saveNamed(): Promise<HTMLElement> {
  fireEvent.click(await screen.findByRole('button', { name: '⟦notifications.addChannel⟧' }));
  const name = await screen.findByRole('textbox', { name: '⟦notifications.channelName⟧' });
  fireEvent.change(name, { target: { value: 'Ops' } });
  fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));

  return name;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ChannelsPanel: відмова збереження біля поля', () => {
  it('поле назване сервером (recipients) — підпис під полем отримувачів', async () => {
    mockServer({ detail: 'Not an e-mail address.', messageKey: 'err.ECR-REQ-0422.recipients', field: 'recipients' });
    show();
    const name = await saveNamed();

    const error = await screen.findByText('Not an e-mail address.');
    expect(error.closest('.mantine-InputWrapper-root')?.contains(name)).toBe(false);
    expect(error.closest('[data-testid="form-error"]')).toBeNull();
  });

  it('поле невідоме — рядок над формою, а не під «Name»', async () => {
    mockServer({ detail: 'The channel cannot be saved now.', messageKey: 'err.ECR-REQ-0422.other' });
    show();
    const name = await saveNamed();

    await waitFor(() => expect(screen.getByTestId('form-error').textContent).toContain('The channel cannot be saved now.'));
    expect(name.getAttribute('aria-invalid')).not.toBe('true');
  });
});
