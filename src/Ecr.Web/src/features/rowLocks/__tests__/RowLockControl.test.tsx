import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import type { JSX } from 'react';
import { apiFetch } from '@/api/client';
import type { TableSliceDto } from '@/api/types';
import { rowLocksKey, type RowLockDto } from '@/features/documents/rowLocks/api';
import { publishFocus, resetFocus } from '@/features/grid/focusStore';
import { testTheme } from '@/test/render';
import { RowLockControl } from '../RowLockControl';
import { useRowLocks } from '../useRowLocks';

/**
 * ✎ B139 (B75): grid row lock buttons, the «Lock rows…» dialog and the lock list with «Unlock».
 *
 * ⚠ No catalog: texts are keys in markers (`⟦rowLock.lockAction⟧`). The server is a `fetch` stub.
 */
const DocumentId = 96;
const PeriodKey = 202611;
const TableInstanceId = 501;
const Table = { sheetCode: 'S1', tableCode: 'T1', sheetCopyId: null };

const Slice = {
  columns: [],
  rows: [
    { rowKey: 'R1', label: 'Boiler 1' },
    { rowKey: 'R2', label: 'Boiler 2' },
    // ✎ Paging: a row that is not loaded yet has no key.
    { rowKey: '', label: null },
  ],
} as unknown as TableSliceDto;

function lock(over: Partial<RowLockDto> = {}): RowLockDto {
  return {
    canUnlock: true,
    id: 5,
    isActive: true,
    lockFrom: '2026-11-01',
    lockUntil: '2026-11-30',
    note: 'audit',
    ownerDisplayName: 'A. Serikbayev',
    ownerUserId: 3,
    rowKey: 'R2',
    sheetCode: 'S1',
    sheetCopyId: null,
    tableCode: 'T1',
    ...over,
  };
}

interface Sent {
  readonly method: string;
  readonly url: string;
  readonly body: unknown;
}

let sent: Sent[] = [];

/** Document card in the cache (`GET /documents/{id}?periodKey=`): only what the button reads. */
interface Card {
  readonly canLockRows?: boolean | null;
}

const CardKey = ['document', DocumentId, PeriodKey];

function show(permissions: string[], locks: RowLockDto[] = [], card?: Card): QueryClient {
  sent = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = String(init?.method ?? 'GET');
      const json = (body: unknown, status = 200): Response =>
        new Response(body === null ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/api/v1/me')) {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions, simulatedForUserId: null, userId: 9, userName: 'tester' });
      }
      if (url.includes('/row-locks') && method !== 'GET') {
        sent.push({ method, url, body: init?.body === undefined || init.body === null ? null : JSON.parse(String(init.body)) });
        return method === 'DELETE' ? json(null, 204) : json([lock({ id: 77, rowKey: 'R1' })], 201);
      }

      return json([]);
    }),
  );

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  // ⚠ The card is put in the cache by the document page (`DocumentPage`); the button only reads it and requests nothing itself.
  if (card !== undefined) client.setQueryData(CardKey, { id: DocumentId, ...card });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <RowLockControl
          documentId={DocumentId}
          periodKey={PeriodKey}
          tableInstanceId={TableInstanceId}
          table={Table}
          slice={Slice}
          locks={locks}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

/** Session read (`/me`), and there is no «Lock rows…» button. */
async function expectNoLockButton(): Promise<void> {
  await waitFor(() =>
    expect(vi.mocked(fetch).mock.calls.some(([input]) => String(input).includes('/api/v1/me'))).toBe(true),
  );
  // One queue turn: the `/me` response reached the component (with the right the button would already be there).
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 0));
  });
  expect(screen.queryByRole('button', { name: LockButton })).toBeNull();
}

/** Row 0 in focus → «Lock rows…» → dates → «Lock»: one POST with the table address. */
async function lockFocusedRowThroughDialog(): Promise<void> {
  act(() => publishFocus(TableInstanceId, PeriodKey, { rowIndex: 0, columnCode: 'A' } as never));

  const button = await screen.findByRole('button', { name: LockButton });
  await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(button);

  const dialog = await screen.findByRole('dialog');
  const save = await screen.findByRole('button', { name: /rowLock\.lockVerb/ });
  const [from, to] = Array.from(dialog.querySelectorAll('input')).filter((input) => input.type !== 'hidden');
  if (from === undefined || to === undefined) throw new Error('полів дат немає');
  fireEvent.change(from, { target: { value: '2026-11-10' } });
  fireEvent.blur(from);
  fireEvent.change(to, { target: { value: '2026-11-20' } });
  fireEvent.blur(to);
  await waitFor(() => expect((save as HTMLButtonElement).disabled).toBe(false));
  fireEvent.click(save);

  await waitFor(() => expect(sent).toHaveLength(1));
  expect(sent[0]?.method).toBe('POST');
  expect(sent[0]?.url).toContain(`/api/v1/documents/${String(DocumentId)}/row-locks`);
  expect((sent[0]?.body as { rowKeys?: string[] }).rowKeys).toEqual(['R1']);
}

const LockButton = /rowLock\.lockAction/;
const ListButton = /rowLock\.listAction/;

/*
 * ⛔ F13 (B139, item e): the dialog and the list are `lazy()` chunks (`RowLockControl.tsx`), and the dialog pulls `@mantine/dates`.
 * Without a warm-up the first test that opens the dialog paid for the import and transform of the chunk INSIDE its own
 * time budget — under CPU load it did not fit (`findByRole('dialog')` / test timeout). The modules
 * are loaded here once, before the tests; `lazy()` in the component then takes them from the module cache. The hook time is for import,
 * the test budgets themselves are unchanged.
 */
beforeAll(async () => {
  await Promise.all([import('../RowLockDialog'), import('../RowLocksPanel')]);
}, 120_000);

afterEach(() => {
  resetFocus();
  vi.unstubAllGlobals();
});

describe('useRowLocks (B139)', () => {
  it('відповідь не масивом не валить сітку: блокувань немає', async () => {
    // ⛔ RED before the fix: `renderFeedback` (the document page with the shared mock `{}`) crashed in render
    // «(rowLocks.data ?? []).filter is not a function».
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } })));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const { result } = renderHook(() => useRowLocks(DocumentId, PeriodKey), {
      wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
    });

    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(result.current.data).toEqual([]);
  });
});

describe('RowLockControl (B139)', () => {
  it('без права Document.RowLock і без блокувань — нічого', async () => {
    show(['Document.View']);

    await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled());
    expect(screen.queryByRole('button', { name: LockButton })).toBeNull();
    expect(screen.queryByRole('button', { name: ListButton })).toBeNull();
  });

  it('без права, але з блокуваннями — лише перелік (без «Заблокувати рядки…»)', async () => {
    show(['Document.View'], [lock({ canUnlock: false })]);

    fireEvent.click(await screen.findByRole('button', { name: ListButton }));
    // The row name is a label, not a technical key; no «Unlock»: the server did not allow it (`canUnlock = false`).
    expect(await screen.findByText('Boiler 2')).toBeTruthy();
    expect(screen.queryByText('R2')).toBeNull();
    expect(screen.queryByRole('button', { name: /rowLock\.release/ })).toBeNull();
    expect(screen.queryByRole('button', { name: LockButton })).toBeNull();
  });

  it('з правом, без виділеного рядка — кнопка вимкнена з причиною для читалки', async () => {
    show(['Document.View', 'Document.RowLock']);

    const button = await screen.findByRole('button', { name: LockButton });
    expect((button as HTMLButtonElement).disabled).toBe(true);
    const hint = document.getElementById(button.getAttribute('aria-describedby') ?? '');
    expect(hint?.textContent).toContain('rowLock.pickHint');
  });

  it('виділення сягає ще не завантаженого рядка — кнопка вимкнена з причиною, порожній ключ не надсилається', async () => {
    show(['Document.View', 'Document.RowLock']);
    act(() => publishFocus(TableInstanceId, PeriodKey, { rowIndex: 2, columnIndex: 0 }));

    const button = await screen.findByRole('button', { name: LockButton });
    expect((button as HTMLButtonElement).disabled).toBe(true);
    expect(document.getElementById(button.getAttribute('aria-describedby') ?? '')?.textContent).toContain('grid.rowLoading');
  });

  it('з правом і рядком у фокусі — діалог шле POST з адресою таблиці, рядком і датами', async () => {
    show(['Document.View', 'Document.RowLock']);
    act(() => publishFocus(TableInstanceId, PeriodKey, { rowIndex: 0, columnCode: 'A' } as never));

    const button = await screen.findByRole('button', { name: LockButton });
    await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(button);

    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('Boiler 1');
    const save = await screen.findByRole('button', { name: /rowLock\.lockVerb/ });
    // ⛔ Without the «to» date the form does not go: the button is disabled.
    expect((save as HTMLButtonElement).disabled).toBe(true);

    const [from, to] = Array.from(dialog.querySelectorAll('input')).filter((input) => input.type !== 'hidden');
    if (from === undefined || to === undefined) throw new Error('полів дат немає');
    // The date field accepts only `YYYY-MM-DD` (`StrictDateInput`).
    fireEvent.change(from, { target: { value: '2026-11-10' } });
    fireEvent.blur(from);
    fireEvent.change(to, { target: { value: '2026-11-20' } });
    fireEvent.blur(to);

    await waitFor(() => expect((save as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(save);

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.method).toBe('POST');
    expect(sent[0]?.url).toContain(`/api/v1/documents/${String(DocumentId)}/row-locks`);
    expect(sent[0]?.body).toEqual({
      periodKey: PeriodKey,
      sheetCode: 'S1',
      tableCode: 'T1',
      sheetCopyId: null,
      rowKeys: ['R1'],
      fromDate: '2026-11-10',
      toDate: '2026-11-20',
      note: null,
    });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  /**
   * ✎ rowlock-split: refresh after creation — a prop from the grid (`useRowLocksRefresh`), because the lazy dialog does not import
   * its modules (PSS-20 budget). Mutation: do not pass `refresh` to the dialog (an empty function) → the list does not become stale
   */
  it('після створення перелік блокувань документа за період стає застарілим', async () => {
    const client = show(['Document.View', 'Document.RowLock']);
    const locksKey = rowLocksKey(DocumentId, PeriodKey);
    client.setQueryData(locksKey, []);
    expect(client.getQueryState(locksKey)?.isInvalidated).toBe(false);

    await lockFocusedRowThroughDialog();

    await waitFor(() => expect(client.getQueryState(locksKey)?.isInvalidated).toBe(true));
  });

  /*
   * ✎ B143 (D-538): «Lock rows…» — by the document card flag `canLockRows` (a server decision: a holder of
   * the `Document.RowLock` right or the document OWNER with Write on the table; closed period, archive, simulation — no).
   * The right from `/me` is only a fallback rule while there is no flag (card not arrived, no period, older server).
   *
   * ⛔ Mutations (`RowLockControl.tsx`, `mayLockRows`): ignore the flag (right only) — (1) and (4) go red;
   * `false` as «no flag» — (4); the button always — (2), (4), (6); read the card by another key — (1), (4), (7).
   */
  describe('B143: видимість за canLockRows картки документа', () => {
    it('(1) власник без права, canLockRows = true — кнопка є, діалог шле POST', async () => {
      show(['Document.View'], [], { canLockRows: true });

      await lockFocusedRowThroughDialog();
    });

    it('(2) не власник без права, canLockRows = false — кнопки немає', async () => {
      show(['Document.View'], [], { canLockRows: false });

      await expectNoLockButton();
    });

    it('(3) носій права, canLockRows = true — кнопка є', async () => {
      show(['Document.View', 'Document.RowLock'], [], { canLockRows: true });

      expect(await screen.findByRole('button', { name: LockButton })).toBeTruthy();
    });

    it('(4) носій права, canLockRows = false (закритий період) — кнопки немає, перелік лишається', async () => {
      show(['Document.View', 'Document.RowLock'], [lock({ canUnlock: false })], { canLockRows: false });

      await expectNoLockButton();
      expect(screen.getByRole('button', { name: ListButton })).toBeTruthy();
    });

    it.each([
      { name: 'картки в кеші немає', card: undefined },
      { name: 'картка без прапорця (старіший сервер)', card: {} },
      { name: 'canLockRows = null (картка без періоду)', card: { canLockRows: null } },
    ])('(5) прапорця немає ($name) + право — кнопка є (запасне правило)', async ({ card }) => {
      show(['Document.View', 'Document.RowLock'], [], card);

      expect(await screen.findByRole('button', { name: LockButton })).toBeTruthy();
    });

    it.each([
      { name: 'картки в кеші немає', card: undefined },
      { name: 'canLockRows = null (картка без періоду)', card: { canLockRows: null } },
    ])('(6) прапорця немає ($name), права немає — кнопки немає', async ({ card }) => {
      show(['Document.View'], [], card);

      await expectNoLockButton();
    });

    it('(7) картка дійшла пізніше за сітку — кнопка з’являється без нового запиту картки', async () => {
      const client = show(['Document.View']);
      await expectNoLockButton();

      act(() => {
        client.setQueryData(CardKey, { id: DocumentId, canLockRows: true });
      });

      expect(await screen.findByRole('button', { name: LockButton })).toBeTruthy();
      // ⛔ No second card request: it is loaded by the document page.
      const cardRequests = vi.mocked(fetch).mock.calls.filter(([input]) =>
        /\/api\/v1\/documents\/\d+(\?|$)/.test(String(input)),
      );
      expect(cardRequests).toHaveLength(0);
    });

    it('(8) поруч із запитом сторінки: інвалідація картки перечитує її ОДИН раз, кнопка йде за новим прапорцем', async () => {
      // The document page holds the card request (with `queryFn`), the button — only a subscription to the same key.
      let served = 0;
      let flag = false;
      vi.stubGlobal(
        'fetch',
        vi.fn(async (input: RequestInfo | URL) => {
          const url = String(input);
          const json = (body: unknown): Response =>
            new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
          if (url.includes('/api/v1/me')) {
            return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Document.View'], simulatedForUserId: null, userId: 9, userName: 'tester' });
          }
          if (/\/api\/v1\/documents\/\d+\?periodKey=/.test(url)) {
            served += 1;

            return json({ id: DocumentId, canLockRows: flag });
          }

          return json([]);
        }),
      );

      function Page(): JSX.Element {
        useQuery({
          queryKey: CardKey,
          queryFn: () => apiFetch(`/api/v1/documents/${String(DocumentId)}?periodKey=${String(PeriodKey)}`),
        });

        return <RowLockControl documentId={DocumentId} periodKey={PeriodKey} tableInstanceId={TableInstanceId} table={Table} slice={Slice} locks={[]} />;
      }

      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      render(
        <MantineProvider theme={testTheme}>
          <QueryClientProvider client={client}>
            <Page />
          </QueryClientProvider>
        </MantineProvider>,
      );

      await waitFor(() => expect(served).toBe(1));
      await expectNoLockButton();

      flag = true;
      await act(async () => {
        await client.invalidateQueries({ queryKey: CardKey });
      });

      expect(await screen.findByRole('button', { name: LockButton })).toBeTruthy();
      expect(served).toBe(2);
    });
  });

  it('перелік: «Зняти» шле DELETE саме цього блокування', async () => {
    show(['Document.View'], [lock({ id: 5 }), lock({ id: 6, rowKey: 'R1', canUnlock: false })]);

    fireEvent.click(await screen.findByRole('button', { name: ListButton }));
    const release = await screen.findAllByRole('button', { name: /rowLock\.release/ });
    // One button: the second lock has `canUnlock = false`.
    expect(release).toHaveLength(1);
    fireEvent.click(release[0] as HTMLElement);

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.method).toBe('DELETE');
    expect(sent[0]?.url).toMatch(/\/row-locks\/5$/);
  });

  describe('діалог: чому «Заблокувати» вимкнена', () => {
    async function openDialog(): Promise<{ save: HTMLButtonElement; from: HTMLInputElement; to: HTMLInputElement; dialog: HTMLElement }> {
      show(['Document.RowLock']);
      act(() => publishFocus(TableInstanceId, PeriodKey, { rowIndex: 0, columnCode: 'A' } as never));
      const button = await screen.findByRole('button', { name: LockButton });
      await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
      fireEvent.click(button);
      const dialog = await screen.findByRole('dialog');
      const save = (await screen.findByRole('button', { name: /rowLock\.lockVerb/ })) as HTMLButtonElement;
      const [from, to] = Array.from(dialog.querySelectorAll('input')).filter((input) => input.type !== 'hidden');
      if (from === undefined || to === undefined) throw new Error('полів дат немає');

      return { save, from, to, dialog };
    }

    it('порожня «По» — спокійна підказка (не помилка), після вибору дати зникає', async () => {
      const { save, from, to, dialog } = await openDialog();

      const hint = dialog.querySelector('[data-row-lock-hint="required"]');
      expect(hint?.textContent).toContain('rowLock.toRequired');
      expect(dialog.querySelector('[role="alert"]')).toBeNull();
      expect(save.disabled).toBe(true);

      fireEvent.change(from, { target: { value: '2026-11-10' } });
      fireEvent.blur(from);
      fireEvent.change(to, { target: { value: '2026-11-20' } });
      fireEvent.blur(to);

      await waitFor(() => expect(save.disabled).toBe(false));
      expect(dialog.querySelector('[data-row-lock-hint="required"]')).toBeNull();
      expect(dialog.querySelector('[data-row-lock-hint="inclusive"]')?.textContent).toContain('rowLock.toHint');
    });

    it('кінець раніше за початок — помилка, як і раніше', async () => {
      const { save, from, to, dialog } = await openDialog();

      fireEvent.change(from, { target: { value: '2026-11-10' } });
      fireEvent.blur(from);
      fireEvent.change(to, { target: { value: '2026-11-09' } });
      fireEvent.blur(to);

      await waitFor(() => expect(dialog.querySelector('[data-row-lock-error]')?.textContent).toContain('rowLock.errorRange'));
      expect(save.disabled).toBe(true);
    });
  });
});

describe('діалог для вже заблокованого рядка (fx-live-b87-meds AC-3)', () => {
  async function openFor(rowIndex: number, locks: RowLockDto[]): Promise<HTMLElement> {
    show(['Document.RowLock'], locks);
    act(() => publishFocus(TableInstanceId, PeriodKey, { rowIndex, columnCode: 'A' } as never));
    const button = await screen.findByRole('button', { name: LockButton });
    await waitFor(() => expect((button as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(button);

    return screen.findByRole('dialog');
  }

  // Tester b87: the dialog opened for an already locked row with no hint at all. Now — who and until which day; for another row
  // or another table (someone else's lock) there is no hint.
  it.each([
    { rowIndex: 1, label: 'Boiler 2', owner: 'A. Serikbayev', until: '2026-11-30', locks: [lock({ rowKey: 'R2' })] },
    { rowIndex: 0, label: 'Boiler 1', owner: 'M. Ivanova', until: '2027-02-15', locks: [lock({ id: 8, rowKey: 'R1', ownerDisplayName: 'M. Ivanova', lockUntil: '2027-02-15' })] },
  ])('рядок $label: діалог показує наявне блокування ($owner, до $until)', async ({ rowIndex, label, owner, locks }) => {
    const dialog = await openFor(rowIndex, locks);

    const existing = dialog.querySelector('[data-row-lock-existing]');
    expect(existing, 'підказки про наявне блокування немає').not.toBeNull();
    expect(existing?.textContent).toContain(label);
    expect(existing?.textContent).toContain(owner);
    expect(existing?.textContent).toContain('rowLock.badgeHint');
  });

  it.each([
    { name: 'інший рядок', rowIndex: 0, locks: [lock({ rowKey: 'R2' })] },
    { name: 'інша таблиця', rowIndex: 1, locks: [lock({ rowKey: 'R2', tableCode: 'T9' })] },
    { name: 'блокування ще не почате', rowIndex: 1, locks: [lock({ rowKey: 'R2', isActive: false })] },
  ])('без блокування цього рядка ($name) підказки немає', async ({ rowIndex, locks }) => {
    const dialog = await openFor(rowIndex, locks);

    expect(dialog.querySelector('[data-row-lock-existing]')).toBeNull();
  });
});

