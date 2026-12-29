import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { PermitPage } from '@/pages/admin/PermitPage';
import { getRegistryRows } from '@/features/registries/rows/api';
import { hasUnsavedChanges } from '@/shared/ui/unsavedSources';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { TestProviders } from '@/test/render';
import * as permitsApi from '../../api/permitsApi';
import * as typesApi from '../../api/typesApi';
import { fakeImportServer, importResponse } from './importFixtures';
import { permit, permitType, rowsFor } from './permitFixtures';

/** D03: what a person typed in the drawer of a permit row is not dropped by Esc, a click beside the drawer or "Close" without a question. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));
vi.mock('@/features/permits/api/permitsApi', () => ({
  getPermit: vi.fn(),
  updatePermit: vi.fn(),
  activatePermit: vi.fn(),
  endPermit: vi.fn(),
  renewPermit: vi.fn(),
  deletePermit: vi.fn(),
}));
vi.mock('@/features/permits/api/typesApi', () => ({ getPermitType: vi.fn() }));
vi.mock('@/features/registries/rows/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/registries/rows/api')>()),
  getRegistryRows: vi.fn(),
  saveBatch: vi.fn(),
}));
vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: ['Registry.View', 'Registry.EditData'], isSimulation: false } }),
}));

beforeAll(async () => {
  await Promise.all([
    import('@/features/permits/permit/TableTab'),
    import('@/features/permits/permit/RowDrawer'),
    import('@/shared/dates/DateInputWithStyles'),
  ]);
}, 60_000);

beforeEach(() => {
  const importServer = fakeImportServer();
  vi.mocked(apiFetch).mockImplementation((path: string, init?: RequestInit) =>
    Promise.resolve(path === '/api/v1/units' ? [{ id: 7, code: 't/yr' }] : (importResponse(importServer, path, init) ?? [])) as never,
  );
  vi.mocked(typesApi.getPermitType).mockResolvedValue(permitType());
  vi.mocked(getRegistryRows).mockImplementation((code, query) => Promise.resolve(rowsFor(code, query?.parentEntryId)));
  vi.mocked(permitsApi.getPermit).mockResolvedValue(permit());
});
afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

const Question = Catalog['permits.groups.drawer.discardTitle'] ?? '';
const KeepEditing = Catalog['permits.groups.drawer.keepEditing'] ?? '';
const Discard = Catalog['permits.groups.drawer.discardVerb'] ?? '';

async function openNewRow(): Promise<HTMLElement> {
  render(
    <TestProviders>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/permits/5?tab=Limits']}>
          <Routes>
            <Route path="/admin/permits/:id" element={<PermitPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </TestProviders>,
  );
  await screen.findByText('Outfall A');
  fireEvent.click(screen.getByRole('button', { name: 'Add row' }));

  return screen.findByRole('dialog', { name: 'New row' });
}

const nameField = (): HTMLInputElement => screen.getByRole('textbox', { name: /^Name/ });

describe('RowDrawer: unsaved values', () => {
  it.each([
    ['Esc', () => fireEvent.keyDown(nameField(), { key: 'Escape' })],
    ['a click beside the drawer', () => fireEvent.click(document.querySelector('.mantine-Drawer-overlay') ?? document.body)],
    ['"Close"', () => fireEvent.click(screen.getAllByRole('button', { name: 'Close' }).at(-1) ?? document.body)],
  ])('%s asks first, and "Keep editing" keeps the typed value', async (_way, leave) => {
    await openNewRow();
    fireEvent.change(nameField(), { target: { value: 'Outfall C' } });
    expect(hasUnsavedChanges()).toBe(true);

    leave();

    await screen.findByRole('dialog', { name: Question });
    fireEvent.click(screen.getByRole('button', { name: KeepEditing }));
    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: Question })).toBeNull();
    });
    expect(nameField().value).toBe('Outfall C');
  });

  it('"Discard" closes the drawer, and nothing unsaved is left behind', async () => {
    await openNewRow();
    fireEvent.change(nameField(), { target: { value: 'Outfall C' } });
    fireEvent.keyDown(nameField(), { key: 'Escape' });
    await screen.findByRole('dialog', { name: Question });

    fireEvent.click(screen.getByRole('button', { name: Discard }));

    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: 'New row' })).toBeNull();
    });
    expect(hasUnsavedChanges()).toBe(false);
  });

  it('a reload or a closed tab makes the browser ask while a typed value is there, and only then', async () => {
    const asks = (): boolean => !window.dispatchEvent(new Event('beforeunload', { cancelable: true }));
    await openNewRow();
    expect(asks()).toBe(false);

    fireEvent.change(nameField(), { target: { value: 'Outfall C' } });
    expect(asks()).toBe(true);

    fireEvent.keyDown(nameField(), { key: 'Escape' });
    fireEvent.click(await screen.findByRole('button', { name: Discard }));
    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: 'New row' })).toBeNull();
    });
    expect(asks()).toBe(false);
  });

  it('a drawer in which nothing was typed closes at once', async () => {
    await openNewRow();
    expect(hasUnsavedChanges()).toBe(false);

    fireEvent.keyDown(nameField(), { key: 'Escape' });

    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: 'New row' })).toBeNull();
    });
    expect(screen.queryByRole('dialog', { name: Question })).toBeNull();
  });
});
