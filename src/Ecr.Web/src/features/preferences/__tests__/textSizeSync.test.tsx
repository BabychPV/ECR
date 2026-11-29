import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, renderHook, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX, ReactNode } from 'react';
import { usePreferenceSync } from '../usePreferenceSync';
import { applyTextSize, setTextSize, storedTextSize, textSize } from '@/shared/theme/textSize';
import { TextSizeSwitcher } from '@/shared/ui/TextSizeSwitcher';

/** Розмір тексту A / A+ / A++: читання/запис налаштування, сервер перемагає, кнопки. */

interface Call {
  method: string;
  url: string;
  body: unknown;
}

let calls: Call[] = [];
let server: { key: string; value: unknown; updatedAt: string }[] = [];

beforeEach(() => {
  calls = [];
  server = [];
  localStorage.clear();
  delete document.documentElement.dataset['ecrTextSize'];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      const body = typeof init?.body === 'string' ? (JSON.parse(init.body) as unknown) : undefined;
      calls.push({ method, url, body });

      if (url === '/api/v1/me/preferences' && method === 'GET') {
        return new Response(JSON.stringify(server), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      if (url.startsWith('/api/v1/me/preferences/') && method === 'PUT') {
        const key = decodeURIComponent(url.slice('/api/v1/me/preferences/'.length));
        return new Response(JSON.stringify({ key, value: body, updatedAt: '2026-11-29T00:00:00Z' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: {} }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function wrapper({ children }: { children: ReactNode }): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return (
    <MantineProvider>
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    </MantineProvider>
  );
}

async function settle(): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 20));
  });
}

const puts = (): Call[] => calls.filter((c) => c.method === 'PUT' && c.url.endsWith('/textSize'));

describe('textSize — AC-1', () => {
  it('без вибору — normal; запис і читання з localStorage', () => {
    expect(textSize()).toBe('normal');
    expect(storedTextSize()).toBeNull();

    setTextSize('xlarge');

    expect(textSize()).toBe('xlarge');
    expect(storedTextSize()).toBe('xlarge');
  });

  it('значення сервера перемагає локальне і ставить атрибут кореня', async () => {
    setTextSize('large');
    server = [{ key: 'textSize', value: 'xlarge', updatedAt: '2026-11-29T00:00:00Z' }];

    renderHook(() => usePreferenceSync(true), { wrapper });

    await waitFor(() => {
      expect(textSize()).toBe('xlarge');
    });
    expect(document.documentElement.dataset['ecrTextSize']).toBe('xlarge');
    expect(puts()).toHaveLength(0);
  });

  it('непридатне значення сервера не застосовується', async () => {
    server = [{ key: 'textSize', value: 'huge', updatedAt: '2026-11-29T00:00:00Z' }];

    renderHook(() => usePreferenceSync(true), { wrapper });
    await settle();

    expect(textSize()).toBe('normal');
  });

  it('локальний вибір без серверного переноситься на сервер один раз', async () => {
    setTextSize('large');

    renderHook(() => usePreferenceSync(true), { wrapper });
    await settle();

    expect(puts()).toHaveLength(1);
    expect(puts()[0]?.body).toBe('large');
  });

  it('кнопки: aria-pressed, вибір пише на сервер і ставить атрибут', async () => {
    const user = userEvent.setup();
    applyTextSize('normal');

    function Probe(): JSX.Element {
      usePreferenceSync(true);
      return <TextSizeSwitcher publicScope />;
    }

    render(<Probe />, { wrapper });
    await settle();

    expect(screen.getByTestId('text-size-normal').getAttribute('aria-pressed')).toBe('true');
    expect(screen.getByTestId('text-size-xlarge').getAttribute('aria-pressed')).toBe('false');
    expect(screen.getByTestId('text-size-xlarge').textContent).toBe('A++');
    expect(screen.getByTestId('text-size-large').getAttribute('aria-label')).toMatch(/large/i);

    await user.click(screen.getByTestId('text-size-xlarge'));
    await settle();

    expect(screen.getByTestId('text-size-xlarge').getAttribute('aria-pressed')).toBe('true');
    expect(document.documentElement.dataset['ecrTextSize']).toBe('xlarge');
    expect(textSize()).toBe('xlarge');
    expect(puts().map((c) => c.body)).toEqual(['xlarge']);
  });
});
