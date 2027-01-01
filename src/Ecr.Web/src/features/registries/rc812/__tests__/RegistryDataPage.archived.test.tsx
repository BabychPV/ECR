import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import { loadCatalog } from '@/shared/i18n';
import { mockServer, showDataPage } from './fixtures';

vi.mock('@/features/registries/systemRegistryCodes', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/registries/systemRegistryCodes')>()),
  useSystemRegistryCodes: () => ({
    data: new Map([['gas.stream', 'STREAM'], ['gas.case', 'STREAM_CASE'], ['gas.composition', 'GAS_COMPOSITION']]),
    isSuccess: true,
    isPending: false,
    error: null,
    refetch: () => undefined,
  }),
}));

/** F445: the entries of an archived registry are shown by its name and with a mark; nothing on the page offers a change the server refuses. */
describe('RegistryDataPage of an archived registry', () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it('shows the name, the mark and why it is read only, and offers no change', async () => {
    mockServer({ archived: true });
    await loadCatalog('en', 'private');
    showDataPage();

    expect((await screen.findByRole('grid', { name: 'Stream cases' })).textContent).toContain('370 Winter');
    expect(screen.getByRole('heading', { name: 'Stream cases' })).toBeDefined();
    expect(screen.getByTestId('registry-archived').textContent).toBe('Archived');
    expect(screen.getByText('This registry is archived: its entries can be read but not changed until it is restored.')).toBeDefined();
    expect(screen.queryByRole('button', { name: /^Save/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /new entry|add row/i })).toBeNull();
  });

  it('of a registry in use has no mark and offers Save', async () => {
    mockServer();
    await loadCatalog('en', 'private');
    showDataPage();

    expect((await screen.findByRole('grid', { name: 'Stream cases' })).textContent).toContain('370 Winter');
    expect(screen.queryByTestId('registry-archived')).toBeNull();
    expect(screen.getByRole('button', { name: /^Save/ })).toBeDefined();
  });
});
