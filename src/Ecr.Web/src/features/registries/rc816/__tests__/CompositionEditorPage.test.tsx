import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CompositionEditorPage } from '../CompositionEditorPage';
import { mockServer } from './compositionServer';
import { chooseOption } from '@/test/mantineSelect';
import { testTheme } from '@/test/render';

/**
 * Редактор master-detail (`ФВ-8.16`): кейси потоку й склад газу кейсу редагуються як одна таблиця.
 *
 * ⚠ Каталог рядків не завантажений — підписи приходять ключами в `⟦…⟧` разом із параметрами, тож
 * Σ перевіряється саме тим числом, яке отримав `t()`.
 */

function show(code = 'STREAM_CASE', client = new QueryClient({ defaultOptions: { queries: { retry: false } } })): void {

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[`/admin/registries/${code}/composition`]}>
          <Routes>
            <Route path="/admin/registries/:code/composition" element={<CompositionEditorPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function openCase(label: string): Promise<HTMLElement> {
  fireEvent.click(await screen.findByRole('button', { name: label }));
  return waitFor(() => {
    const table = document.querySelector<HTMLElement>('[data-rc816-table="GAS_COMPOSITION"]');
    if (table === null) throw new Error('панель складу ще не з\'явилась');
    return table;
  });
}

function sumText(): string {
  return document.querySelector('[data-rc816-sum="SUM_100"]')?.textContent ?? '';
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('CompositionEditorPage: master-detail без введення ідентифікаторів', () => {
  it('обраний кейс відкриває лише ЙОГО склад, а поле композиції в складі не показується', async () => {
    const server = mockServer(['Registry.View', 'Registry.EditData']);
    show();

    const table = await openCase('E77');

    expect(server.rowQueries.some((query) => query.startsWith('GAS_COMPOSITION?') && query.includes('parentEntryId=77'))).toBe(true);
    const headers = within(table).getAllByRole('columnheader').map((header) => header.textContent);
    expect(headers).toContain('COMPONENT');
    expect(headers).not.toContain('CASE');
    expect(within(table).getAllByRole('row')).toHaveLength(3);
  });

  it('Σ складу рахується з поточних значень, разом із незбереженими', async () => {
    mockServer(['Registry.View', 'Registry.EditData']);
    show();
    const table = await openCase('E77');

    await waitFor(() => expect(sumText()).toContain('sum=99.8'));
    expect(sumText()).toContain('registries.rc816.sumOk');

    const inputs = within(table).getAllByRole('textbox', { name: 'MOL_PCT' });
    fireEvent.change(inputs[0] as HTMLElement, { target: { value: '50' } });

    expect(sumText()).toContain('sum=89.8');
    expect(sumText()).toContain('registries.rc816.sumOff');
  });

  it('нова частина зберігається пакетом із батьком у полі композиції', async () => {
    const server = mockServer(['Registry.View', 'Registry.EditData']);
    show();
    const table = await openCase('E77');

    const panel = table.closest<HTMLElement>('[data-rc816-panel]') as HTMLElement;
    fireEvent.click(within(panel).getByRole('button', { name: /registries\.rc816\.addPart/ }));
    const selects = await waitFor(() => {
      const found = within(table).getAllByRole('textbox', { name: 'COMPONENT' });
      if (found.length < 3) throw new Error('рядок ще не додано');
      return found;
    });
    await waitFor(() => expect((selects[2] as HTMLInputElement).disabled).toBe(false));
    await chooseOption(selects[2] as HTMLElement, /Ethane/);
    const values = within(table).getAllByRole('textbox', { name: 'MOL_PCT' });
    fireEvent.change(values[2] as HTMLElement, { target: { value: '0.2' } });

    expect(sumText()).toContain('sum=100');

    fireEvent.click(within(panel).getByRole('button', { name: /registries\.rc816\.save/ }));

    await waitFor(() => expect(server.batches).toHaveLength(1));
    const [batch] = server.batches;
    expect(batch?.code).toBe('GAS_COMPOSITION');
    expect(batch?.dryRun).toBe('false');
    expect(batch?.body.items).toEqual([
      { clientRowId: 'n1', op: 'upsert', id: null, code: null, baseVersion: null, values: { CASE: '77', COMPONENT: '6', MOL_PCT: '0.2' } },
    ]);
  });

  it('F246: a changed value that formulas read is saved only after the answer; the check asks nothing', async () => {
    const server = mockServer(['Registry.View', 'Registry.EditData'], { readers: 1 });
    show();
    await screen.findByRole('button', { name: 'E77' });
    const top = document.querySelector<HTMLElement>('[data-rc816-panel="STREAM_CASE"]') as HTMLElement;
    fireEvent.change(within(top).getAllByRole('textbox', { name: 'CASE_NAME' })[0] as HTMLElement, { target: { value: 'Renamed' } });

    fireEvent.click(within(top).getByRole('button', { name: /registries\.rc816\.check/ }));
    await waitFor(() => expect(server.batches.map((batch) => batch.dryRun)).toEqual(['true']));
    expect(server.readersAsked).toEqual([]);

    const save = within(top).getByRole('button', { name: /registries\.rc816\.save/ });
    await waitFor(() => expect(save.hasAttribute('disabled')).toBe(false));
    fireEvent.click(save);
    const saveAnyway = await within(top).findByRole('button', { name: /registries\.readers\.saveAnyway/ });
    expect(server.readersAsked).toEqual(['STREAM_CASE?field=CASE_NAME']);
    expect(server.batches).toHaveLength(1);

    fireEvent.click(saveAnyway);
    await waitFor(() => expect(server.batches.map((batch) => batch.dryRun)).toEqual(['true', 'false']));
  });

  it('поки склад не збережено, інший кейс обрати не можна — правки не губляться мовчки', async () => {
    mockServer(['Registry.View', 'Registry.EditData']);
    show();
    const table = await openCase('E77');

    const other = (): HTMLElement => screen.getByRole('button', { name: 'E78' });
    expect(other().getAttribute('aria-disabled')).toBeNull();
    fireEvent.change(within(table).getAllByRole('textbox', { name: 'MOL_PCT' })[0] as HTMLElement, { target: { value: '1' } });

    await waitFor(() => expect(other().getAttribute('aria-disabled')).toBe('true'));
    // ⚠ Кнопка лишається у фокусі й пояснює, чому недоступна, — а клік нічого не перемикає.
    const describedBy = other().getAttribute('aria-describedby') ?? '';
    expect(document.getElementById(describedBy)?.textContent).toBe('⟦registries.rc816.selectionLocked⟧');
    fireEvent.click(other());
    expect(screen.getByRole('button', { name: 'E77' }).getAttribute('aria-pressed')).toBe('true');
    expect(other().getAttribute('aria-pressed')).toBe('false');
  });

  it('зміна верхнього батька скидає вибір середнього рівня — склад кейсу іншого потоку не лишається на екрані', async () => {
    mockServer(['Registry.View', 'Registry.EditData'], { threeLevels: true });
    show('STREAM');

    fireEvent.click(await screen.findByRole('button', { name: 'S1' }));
    fireEvent.click(await screen.findByRole('button', { name: 'E78' }));
    await waitFor(() => expect(document.querySelector('[data-rc816-panel="GAS_COMPOSITION"]')).not.toBeNull());

    fireEvent.click(screen.getByRole('button', { name: 'S2' }));

    // Кейси S2 на місці, а склад «370 Winter» потоку S1 — ні: інакше правка лягла б не в той потік.
    expect(await screen.findByRole('button', { name: 'E79' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'E78' })).toBeNull();
    expect(document.querySelector('[data-rc816-panel="GAS_COMPOSITION"]')).toBeNull();
    expect(screen.getByRole('button', { name: 'E79' }).getAttribute('aria-pressed')).toBe('false');
  });

  it('поки пакет зберігається, комірки й додавання заблоковані — правка під час запиту не губиться мовчки', async () => {
    let release: () => void = () => undefined;
    const server = mockServer(['Registry.View', 'Registry.EditData'], {
      holdCommit: new Promise<void>((resolve) => (release = resolve)),
    });
    show();
    const table = await openCase('E77');
    const panel = table.closest<HTMLElement>('[data-rc816-panel]') as HTMLElement;

    const values = (): HTMLElement[] => within(table).getAllByRole('textbox', { name: 'MOL_PCT' });
    fireEvent.change(values()[0] as HTMLElement, { target: { value: '60.2' } });
    fireEvent.click(within(panel).getByRole('button', { name: /registries\.rc816\.save/ }));
    await waitFor(() => expect(server.batches).toHaveLength(1));

    expect(values().every((input) => input.hasAttribute('disabled'))).toBe(true);
    expect(within(panel).getByRole('button', { name: /registries\.rc816\.addPart/ }).hasAttribute('disabled')).toBe(true);

    release();
    await waitFor(() => expect(values()[0]?.hasAttribute('disabled')).toBe(false));
  });

  it('після правки «Показати ще» додає довантажені рядки — вони не ховаються за знімком правок (L9-09)', async () => {
    mockServer(['Registry.View', 'Registry.EditData'], { pagedCases: true });
    show();
    await screen.findByRole('button', { name: 'E77' });

    const top = document.querySelector<HTMLElement>('[data-rc816-panel="STREAM_CASE"]') as HTMLElement;
    fireEvent.change(within(top).getAllByRole('textbox', { name: 'CASE_NAME' })[0] as HTMLElement, { target: { value: 'Renamed' } });
    fireEvent.click(within(top).getByRole('button', { name: /registries\.rc816\.more/ }));

    expect(await within(top).findByRole('button', { name: 'E999' })).toBeTruthy();
    // Правка лишилась на місці.
    expect((within(top).getAllByRole('textbox', { name: 'CASE_NAME' })[0] as HTMLInputElement).value).toBe('Renamed');
  });

  it('пошук верхньої панелі — один запит після паузи набору, таблиця не зникає між літерами (L9-19)', async () => {
    const server = mockServer(['Registry.View', 'Registry.EditData']);
    show();
    await screen.findByRole('button', { name: 'E77' });

    const search = screen.getByRole('textbox', { name: /registries\.rc816\.search/ });
    for (const text of ['a', 'ab', 'abc']) fireEvent.change(search, { target: { value: text } });

    await waitFor(() => expect(server.rowQueries.some((query) => query.startsWith('STREAM_CASE?') && query.includes('q=abc'))).toBe(true));
    const searched = server.rowQueries.filter((query) => query.startsWith('STREAM_CASE?') && query.includes('q='));
    expect(searched).toHaveLength(1);
    expect(screen.getByRole('button', { name: 'E77' })).toBeTruthy();
  });

  it('збереження складу скидає сітку даних того самого довідника і сторінку впливу (L9-21)', async () => {
    mockServer(['Registry.View', 'Registry.EditData']);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const gridKey = ['registries', 'rows', 'GAS_COMPOSITION', '', '', ''];
    const impactKey = ['registry-impact', 'GAS_COMPOSITION'];
    client.setQueryData(gridKey, { pages: [], pageParams: [] });
    client.setQueryData(impactKey, { items: [] });
    show('STREAM_CASE', client);
    const table = await openCase('E77');
    const panel = table.closest<HTMLElement>('[data-rc816-panel]') as HTMLElement;

    fireEvent.change(within(table).getAllByRole('textbox', { name: 'MOL_PCT' })[0] as HTMLElement, { target: { value: '60.2' } });
    fireEvent.click(within(panel).getByRole('button', { name: /registries\.rc816\.save/ }));

    await waitFor(() => expect(client.getQueryState(gridKey)?.isInvalidated).toBe(true));
    expect(client.getQueryState(impactKey)?.isInvalidated).toBe(true);
  });

  it('без Registry.EditData — лише перегляд: ні додавання, ні збереження', async () => {
    mockServer(['Registry.View']);
    show();
    await openCase('E77');

    expect(screen.getByText(/registries\.rc816\.readOnly/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /registries\.rc816\.save/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /registries\.rc816\.addPart/ })).toBeNull();
  });

  it('симуляція «очима користувача» з Registry.EditData — лише перегляд (L9-18)', async () => {
    mockServer(['Registry.View', 'Registry.EditData'], { simulation: true });
    show();
    const table = await openCase('E77');

    expect(screen.getByText(/deny\.SimulationReadOnly/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /registries\.rc816\.save/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /registries\.rc816\.addPart/ })).toBeNull();
    expect(within(table).getAllByRole('textbox', { name: 'MOL_PCT' }).every((input) => input.hasAttribute('disabled'))).toBe(true);
  });

  it('довідник-частина показує, чиєю частиною він є, і веде до редактора батька', async () => {
    mockServer(['Registry.View', 'Registry.EditData']);
    show('GAS_COMPOSITION');

    expect(await screen.findByText(/registries\.rc816\.isPartOf \(parent=STREAM_CASE\)/)).toBeTruthy();
    expect(screen.getByRole('link', { name: /registries\.rc816\.openParent/ }).getAttribute('href')).toBe(
      '/admin/registries/STREAM_CASE/composition',
    );
    expect(await screen.findByText(/registries\.rc816\.noChain/)).toBeTruthy();
  });
});
