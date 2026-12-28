import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { RegistryDefDto, RegistryEntryDto } from '@/api/types';
import { RegistryEntryEditor } from '@/features/registries/RegistryEntryEditor';
import { testTheme } from '@/test/render';

/** F158: the form of one record says which formulas and scripts read a changed value, before the save. */
const Registry = {
  id: 11, code: 'PLACES', nameL10n: { values: { en: 'Places' } }, isHierarchical: false, isTemporal: false, sourceKind: 'Local',
  fields: [
    { id: 1, code: 'TITLE', dataType: 'String', isRequired: false, isScopeField: false, lookupRegistryDefId: null, nameL10n: { values: { en: 'Title' } }, unitId: null },
  ],
} as unknown as RegistryDefDto;

const Entry: RegistryEntryDto = { id: 7, code: 'P1', display: 'Place', parentEntryId: null, validFrom: null, validTo: null };

const Detail = {
  id: 7, code: 'P1', displayL10n: { values: { en: 'Place' } }, parentEntryId: null, validFrom: null, validTo: null, values: { TITLE: 'Old title' },
};

vi.mock('@/features/registries/systemRegistryCodes', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/registries/systemRegistryCodes')>()),
  useSystemRegistryCodes: () => ({ data: new Map(), isSuccess: true, isPending: false, error: null, refetch: () => undefined }),
}));

// The network of the parts inside the form.
const network = vi.hoisted(() => ({ load: (): Promise<void> => Promise.resolve() }));
vi.mock('@/shared/ui/lazyPart', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/shared/ui/lazyPart')>();
  const lazyPart: typeof original.lazyPart = (load, NotLoaded) => original.lazyPart(() => network.load().then(load), NotLoaded);
  return { ...original, lazyPart };
});

const answer = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

/** @param readers The answer to "who reads it"; `null` - the question fails. */
function serve(readers: unknown): { posted: unknown[]; asked: string[] } {
  const posted: unknown[] = [];
  const asked: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith('/api/v1/languages')) return answer([{ code: 'en', nameNative: 'English', isDefault: true }]);
      if (url.includes('/value-readers')) {
        asked.push(url);
        return readers === null ? answer({ title: 'Failed', status: 500, errorCode: 'ECR-SYS-0500' }, 500) : answer(readers);
      }
      if (url.endsWith('/entries/7')) return answer(Detail);
      if (url.endsWith('/entries') && init?.method === 'POST') {
        posted.push(JSON.parse(String(init.body)));
        return answer({ id: 7 });
      }
      return answer([]);
    }),
  );

  return { posted, asked };
}

async function rename(): Promise<void> {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <RegistryEntryEditor registry={Registry} entry={Entry} opened onClose={() => {}} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  fireEvent.change(await screen.findByLabelText(/^Title/), { target: { value: 'New title' } });
  fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));
}

afterEach(() => {
  network.load = () => Promise.resolve();
  vi.unstubAllGlobals();
});

describe('RegistryEntryEditor: who reads a changed value', () => {
  // ⚠ First: the list is not loaded yet.
  it('the list was not loaded: the form stays with what was typed, nothing can be saved past it, and the second try shows it', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    network.load = () => Promise.reject(new TypeError('Failed to fetch dynamically imported module'));
    const net = serve({ total: 2, mayRead: 0, namesShown: false, items: [] });
    await rename();

    expect(await screen.findByText(/registries\.readers\.notLoaded⟧/)).toBeDefined();
    const title = (): string => (screen.getByLabelText(/^Title/) as HTMLInputElement).value;
    expect(title()).toBe('New title');
    expect(screen.queryByRole('button', { name: /saveAnyway/ })).toBeNull();

    // Still no network, then «Keep editing»: the question goes away, the value stays.
    fireEvent.click(screen.getByRole('button', { name: /partTryAgain/ }));
    fireEvent.click(await screen.findByRole('button', { name: /registries\.readers\.keepEditing/ }));
    await waitFor(() => expect(document.querySelector('[data-part-not-loaded]')).toBeNull());
    expect(title()).toBe('New title');

    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));
    const again = await screen.findByRole('button', { name: /partTryAgain/ });
    network.load = () => Promise.resolve();
    fireEvent.click(again);
    expect(await screen.findByRole('button', { name: /saveAnyway/ })).toBeDefined();
    expect(title()).toBe('New title');
    expect(net.posted).toHaveLength(0);
    vi.restoreAllMocks();
  });

  it('names the readers; the save waits for the answer', async () => {
    const net = serve({
      total: 1, mayRead: 0, namesShown: true,
      items: [{ kind: 'methodologyFormula', id: '3', label: 'METH v2', route: '/admin/methodologies/1/versions', name: null }],
    });
    await rename();

    expect(await screen.findByRole('link', { name: 'METH v2' })).toBeDefined();
    expect(net.posted).toHaveLength(0);
    expect(net.asked[0]).toContain('field=TITLE');

    fireEvent.click(screen.getByRole('button', { name: /registries\.readers\.saveAnyway/ }));
    await waitFor(() => expect(net.posted).toHaveLength(1));
  });

  it('keep editing sends nothing and leaves the form as it is', async () => {
    const net = serve({ total: 2, mayRead: 1, namesShown: false, items: [] });
    await rename();

    fireEvent.click(await screen.findByRole('button', { name: /registries\.readers\.keepEditing/ }));
    await waitFor(() => expect(document.querySelector('[data-value-readers]')).toBeNull());
    expect(net.posted).toHaveLength(0);
    expect((screen.getByLabelText(/^Title/) as HTMLInputElement).value).toBe('New title');
  });

  it('a failed question is said and does not pass for "nobody reads it"', async () => {
    const net = serve(null);
    await rename();

    expect(await screen.findByRole('button', { name: /registries\.readers\.saveAnyway/ })).toBeDefined();
    expect(document.querySelector('[data-value-readers="failed"]')).not.toBeNull();
    expect(net.posted).toHaveLength(0);
  });
});
