import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { RegistryDefDto, RegistryEntryDto } from '@/api/types';
import { RegistryEntryEditor } from '@/features/registries/RegistryEntryEditor';
import { testTheme } from '@/test/render';

/** D01: two forms of one record are open - the second save must not replace what the first one saved without a word. */
const Registry = {
  id: 11, code: 'PLACES', nameL10n: { values: { en: 'Places' } }, isHierarchical: false, isTemporal: false, sourceKind: 'Local',
  fields: [
    { id: 1, code: 'TITLE', dataType: 'String', isRequired: false, isScopeField: false, lookupRegistryDefId: null, nameL10n: { values: { en: 'Title' } }, unitId: null },
    { id: 2, code: 'NOTE', dataType: 'String', isRequired: false, isScopeField: false, lookupRegistryDefId: null, nameL10n: { values: { en: 'Note' } }, unitId: null },
  ],
} as unknown as RegistryDefDto;

const Entry: RegistryEntryDto = { id: 7, code: 'P1', display: 'Place', parentEntryId: 4, validFrom: null, validTo: null };

vi.mock('@/features/registries/systemRegistryCodes', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/registries/systemRegistryCodes')>()),
  useSystemRegistryCodes: () => ({ data: new Map(), isSuccess: true, isPending: false, error: null, refetch: () => undefined }),
}));

const answer = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

/** The record as the server holds it now; a save that names another version is refused. */
function serve(): { posted: Record<string, unknown>[]; readonly reads: number; changeByOther: () => void } {
  const net = {
    posted: [] as Record<string, unknown>[],
    reads: 0,
    changeByOther: () => {
      stored = { ...stored, version: 'v2', parentEntryId: 5, values: { TITLE: 'By another person', NOTE: 'note' } };
    },
  };
  let stored = {
    id: 7, code: 'P1', displayL10n: { values: { en: 'Place' } }, parentEntryId: 4, validFrom: null, validTo: null,
    values: { TITLE: 'Old title', NOTE: 'note' }, version: 'v1',
  };
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith('/api/v1/languages')) return answer([{ code: 'en', nameNative: 'English', isDefault: true }]);
      if (url.includes('/value-readers')) return answer({ total: 0, mayRead: 0, namesShown: true, items: [] });
      if (url.endsWith('/entries/7')) {
        net.reads += 1;
        return answer(stored);
      }
      if (url.endsWith('/entries') && init?.method === 'POST') {
        const body = JSON.parse(String(init.body)) as Record<string, unknown>;
        net.posted.push(body);
        return body['baseVersion'] === stored.version
          ? answer({ id: 7 })
          : answer({ title: 'Changed', status: 409, errorCode: 'ECR-REG-4093', correlationId: 'c', messageKey: 'err.ECR-REG-4093.entryChanged' }, 409);
      }
      return answer([]);
    }),
  );

  return net;
}

function open(onClose: () => void): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <RegistryEntryEditor registry={Registry} entry={Entry} opened onClose={onClose} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

const save = (): void => {
  fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RegistryEntryEditor: the version of the record', () => {
  it('names the version it was opened with', async () => {
    const net = serve();
    const onClose = vi.fn();
    open(onClose);
    fireEvent.change(await screen.findByLabelText(/^Title/), { target: { value: 'Mine' } });
    save();

    await waitFor(() => expect(net.posted).toHaveLength(1));
    expect(net.posted[0]).toMatchObject({ baseVersion: 'v1', parentEntryId: 4, values: { TITLE: 'Mine' } });
    await waitFor(() => expect(onClose).toHaveBeenCalled());
  });

  it('is refused after a change by another person, also when the record was read again meanwhile, and keeps what was typed', async () => {
    const net = serve();
    const onClose = vi.fn();
    const client = open(onClose);
    const title = await screen.findByLabelText(/^Title/);
    fireEvent.change(title, { target: { value: 'Mine' } });

    net.changeByOther();
    await act(() => client.invalidateQueries({ queryKey: ['registries', 'entries', 'PLACES'] }));
    await waitFor(() => expect(net.reads).toBe(2));
    save();

    await waitFor(() => expect(net.posted).toHaveLength(1));
    // Not the version of the read nobody has seen: the form still shows the old values.
    expect(net.posted[0]).toMatchObject({ baseVersion: 'v1', values: { TITLE: 'Mine' } });
    await waitFor(() => expect(screen.getByRole('button', { name: '⟦common.save⟧' }).hasAttribute('data-loading')).toBe(false));
    expect((screen.getByLabelText(/^Title/) as HTMLInputElement).value).toBe('Mine');
    expect(onClose).not.toHaveBeenCalled();
  });

  it('keeps the record under the parent it has now, not the one of an older list', async () => {
    const net = serve();
    net.changeByOther();
    open(vi.fn());
    fireEvent.change(await screen.findByLabelText(/^Note/), { target: { value: 'new note' } });
    save();

    await waitFor(() => expect(net.posted).toHaveLength(1));
    expect(net.posted[0]).toMatchObject({ baseVersion: 'v2', parentEntryId: 5, values: { NOTE: 'new note' } });
  });
});
