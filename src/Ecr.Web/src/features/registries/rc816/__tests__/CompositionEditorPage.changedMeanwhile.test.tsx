import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { CompositionEditorPage } from '../CompositionEditorPage';
import { mockServer, PartRows } from './compositionServer';

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/registries/STREAM_CASE/composition']}>
          <Routes>
            <Route path="/admin/registries/:code/composition" element={<CompositionEditorPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function openParts(): Promise<HTMLElement> {
  fireEvent.click(await screen.findByRole('button', { name: 'E77' }));
  return waitFor(() => {
    const panel = document.querySelector<HTMLElement>('[data-rc816-panel="GAS_COMPOSITION"]');
    if (panel?.querySelector('table') == null) throw new Error('the parts are not there yet');
    return panel;
  });
}

const amounts = (panel: HTMLElement): string[] =>
  within(panel).getAllByRole('textbox', { name: 'MOL_PCT' }).map((input) => (input as HTMLInputElement).value);

/** F445 (AC-U): the same rule on another screen and another registry. The catalog is not loaded: the texts are keys with their values. */
describe('CompositionEditorPage after somebody else has saved the same parts', () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it('loads what is stored now, keeps the typed value and saves with the new version', async () => {
    let parts = PartRows;
    const server = mockServer(['Registry.View', 'Registry.EditData'], {
      partsNow: () => parts,
      batch: (body) => {
        const rows = body.items.map((item) => {
          const same = parts.some((part) => part.id === item.id && part.version === item.baseVersion);
          return {
            clientRowId: item.clientRowId,
            entryId: item.id,
            status: same ? 'updated' : 'error',
            version: null,
            errors: same ? [] : [{ field: null, errorCode: 'ECR-REG-4093', messageKey: 'err.ECR-REG-4093.entryChanged', params: {} }],
          };
        });
        const applied = rows.every((row) => row.errors.length === 0);
        return { added: 0, applied, deleted: 0, dryRun: false, unchanged: 0, updated: rows.length, rows, rules: [] };
      },
    });
    show();
    const panel = await openParts();
    fireEvent.change(within(panel).getAllByRole('textbox', { name: 'MOL_PCT' })[0] as HTMLElement, { target: { value: '60.2' } });
    parts = PartRows.map((part) =>
      part.id === 501 ? { ...part, version: 'v2', values: { ...part.values, MOL_PCT: { value: '61', display: null, unit: null } } } : part,
    ) as typeof PartRows;

    fireEvent.click(within(panel).getByRole('button', { name: /registries\.rc816\.save/ }));
    const notice = await within(panel).findByTestId('registry-changed-meanwhile');
    expect(server.rowQueries.some((query) => /[?&]id=/.test(query))).toBe(false);
    fireEvent.click(within(notice).getByRole('button', { name: /registries\.changed\.load/ }));

    const loaded = await within(panel).findByTestId('registry-changed-loaded');
    // One request for the changed entries, and only after the press: the opening of the page asks for nothing more than before.
    expect(server.rowQueries.filter((query) => /[?&]id=/.test(query))).toHaveLength(1);
    expect(loaded.textContent).toContain('now=61');
    expect(loaded.textContent).toContain('mine=60.2');
    expect(amounts(panel)).toEqual(['60.2', '39.8']);

    await waitFor(() => expect(within(panel).getByRole('button', { name: /registries\.rc816\.save/ }).hasAttribute('disabled')).toBe(false));
    fireEvent.click(within(panel).getByRole('button', { name: /registries\.rc816\.save/ }));
    await waitFor(() => expect(server.batches).toHaveLength(2));
    expect(server.batches[1]?.body.items[0]).toMatchObject({ id: 501, baseVersion: 'v2', values: { MOL_PCT: '60.2' } });
  });

  it('of an archived registry shows why it is read only and takes no input', async () => {
    mockServer(['Registry.View', 'Registry.EditData'], { partsArchived: true });
    show();
    const panel = await openParts();

    expect(panel.textContent).toContain('registries.data.archived');
    expect(within(panel).getAllByRole('textbox', { name: 'MOL_PCT' }).every((input) => input.hasAttribute('disabled') || input.hasAttribute('readonly'))).toBe(true);
  });
});
