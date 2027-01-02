import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import type { GasStreamDetail } from '../api';
import { StreamFormModal } from '../StreamFormModal';

/**
 * F418: the attributes of a stream were changed by someone else after the form was opened.
 *
 * ⛔ Proof: without `setExisting` after the refusal the second save sends "v1" again and is refused for ever.
 */
configure({ asyncUtilTimeout: 10_000 });

const Opened: GasStreamDetail = {
  id: 11, streamId: 9130, number: '416', name: 'Flare', isOnshore: true, isSour: false, isHmb: false, hmbDoc: null, group: 1, hidden: false,
  canEdit: true, cases: [], version: 'v1', contentVersion: 'c1',
};

beforeAll(async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Catalog }))));
  await loadCatalog('en', 'private');
  vi.unstubAllGlobals();
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const box = (key: string): HTMLInputElement => screen.getByRole('textbox', { name: new RegExp(`^${Catalog[key]!}`) });

describe('StreamFormModal', () => {
  it('a refused save keeps the typed name, takes the number stored now and goes through the second time', async () => {
    const sent: Array<Record<string, unknown>> = [];
    const json = (body: unknown, status = 200): Response =>
      new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
        if (init?.method !== 'PUT') return json({ ...Opened, name: 'Theirs', number: '500', version: 'v2' });
        sent.push(JSON.parse(String(init.body)) as Record<string, unknown>);
        return sent.length === 1
          ? json({ title: 'Changed', status: 409, errorCode: 'ECR-REG-4093', messageKey: 'err.ECR-REG-4093.gasStreamChanged', correlationId: 'c' }, 409)
          : json({ stream: null, queuedYears: [], failedYears: [] });
      }),
    );
    const onSaved = vi.fn();
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient()}>
          <StreamFormModal target={Opened} onClose={vi.fn()} onSaved={onSaved} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.change(box('gasComposition.stream.name'), { target: { value: 'Mine' } });
    const save = (): HTMLButtonElement => screen.getByRole('button', { name: Catalog['common.save']! });
    fireEvent.click(save());

    expect((await screen.findByTestId('gas-changed-meanwhile')).textContent).toContain('Theirs');
    expect(box('gasComposition.stream.name').value).toBe('Mine');
    expect(box('gasComposition.stream.number').value).toBe('500');

    await waitFor(() => expect(save().disabled).toBe(false));
    fireEvent.click(save());
    await waitFor(() => expect(onSaved).toHaveBeenCalled());
    expect(sent.map((body) => [body['baseVersion'], body['name'], body['number']])).toEqual([['v1', 'Mine', '416'], ['v2', 'Mine', '500']]);
  });
});
