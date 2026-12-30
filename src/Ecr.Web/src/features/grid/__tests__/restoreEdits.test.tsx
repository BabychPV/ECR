import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { JSX, ReactNode } from 'react';
import { apiFetch, setLoginRedirect } from '@/api/client';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave, scheduleAutosave } from '@/features/grid/autosave';
import { useDocumentPending } from '@/features/grid/documentPending';
import { compactSlice } from '@/features/grid/sliceFetch';
import { pendingSlices, putPendingEdit, putPendingEdits, resetPending } from '@/features/grid/pendingStore';
import { LoginPage } from '@/pages/LoginPage';
import { DocumentPage } from '@/pages/DocumentPage';

/**
 * `FR-3.6`: edits that died with the session COME BACK, rather than just
 * being mourned.
 *
 * ⚠ The suite goes only through the product's public paths: `useDocumentPending` (like
 * `DocumentPage`), a real `401` via `apiFetch`, a real `LoginPage`,
 * a real `DocumentPage`. No imports from the new modules and no direct
 * writes to browser storage — otherwise a mutation like "write to `localStorage`" or
 * "apply someone else's trail" would slip through: the test would prove that the module works, not
 * that the product works.
 *
 * ⛔ The grid is mocked (`D1-12`, as in the document page suites): `RevoGrid`
 * pulls its own requests and has no bearing on the restore. The slice that the version
 * check reads arrives by the same requests as for the grid.
 */
vi.mock('@/features/grid/SheetTables', () => ({
  SheetTables: (): JSX.Element => <div data-testid="grid-stub" />,
}));

vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({
  CalculationResultsPanel: (): JSX.Element => <div data-testid="calc-stub" />,
}));

const Owner = 42;
const Stranger = 43;
const DocumentId = 7;
const TableInstanceId = 1;

/**
 * Period of the slice that was edited.
 *
 * ⚠ Deliberately NOT the one the page will open (it takes the current one from the calendar):
 * the trail carries the slice address itself, and the restore must not depend on which
 * period the person sees at the moment of return.
 */
const PeriodKey = 202401;

/** Row version at the time of the edit. */
const BaseVersion = 'AAA=';

/** ⛔ Row `r3` was changed by someone else while idle — its edit will not go. */
const ChangedVersion = 'CHANGED=';

const STRINGS: Record<string, string> = {
  'login.title': 'Environmental Compliance Reporting',
  'login.windows': 'Sign in with Windows',
  'login.or': 'or',
  'login.user': 'User name',
  'login.password': 'Password',
  'login.submit': 'Sign in',
  'login.hint': 'hint',
};

let lang = 0;

interface ServerRow {
  readonly rowKey: string;
  readonly rowVersion: string;
  readonly cells: Record<string, string>;
  readonly label?: string;
}

/** Rows the server holds when the document is opened again; `null` - the rows as they were. */
let serverRows: readonly ServerRow[] | null = null;

/** Rows the server sends with one page; the table is longer - the rest is not loaded. */
let pageRows = 200;

/** The table read waits for this: a large table on a slow server. */
let tableRead: Promise<void> = Promise.resolve();

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/**
 * Server: `401` for any API until the session is opened by sign-in.
 *
 * @param meUserId whose profile `/api/v1/me` returns.
 * @param signedIn start already with an open session (scenarios without a sign-in page).
 */
function stubServer(meUserId: number, signedIn = false): void {
  const language = `restore-${String(++lang)}`;
  localStorage.setItem('uiLanguage', language);
  let open = signedIn;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: language, revision: 1, strings: STRINGS });
      }
      if (url.includes('/public/bootstrap')) {
        return json({
          productVersion: '',
          languages: [],
          windowsSignInEnabled: false,
          localSignInEnabled: true,
        });
      }
      if (url.endsWith('/api/v1/login/local')) {
        open = true;
        return new Response(null, { status: 204 });
      }
      if (!open) return new Response(null, { status: 401 });

      if (url.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: [],
          simulatedForUserId: null,
          userId: meUserId,
          userName: 'operator',
        });
      }

      // ⛔ Saving does NOT COMPLETE deliberately. A restored edit is an ordinary
      // unsaved change, so after 500 ms autosave picks it up and, if the
      // server responds, it disappears from the store. The check measures the RESULT of
      // the restore, not the speed of its own `expect` against the debounce.
      if (init?.method === 'PATCH') return await new Promise<Response>(() => undefined);

      if (url.includes('/tables/status')) return json([]);

      // Table rows: row versions are checked against them. ✎ Paging: the table is opened (`compact?rows=`, its first page) and the
      // rows of the edits are read by key (`rows/by-keys`) - the restore asks the server, not the cache, and never the whole table.
      const rows = (serverRows ?? [
        { cells: {}, rowKey: 'r1', rowVersion: BaseVersion },
        { cells: {}, rowKey: 'r2', rowVersion: BaseVersion },
        { cells: {}, rowKey: 'r3', rowVersion: ChangedVersion },
      ]).map((row, ordinal) => ({ label: null, ...row, isOrphaned: false, ordinal, rowKind: 'Item' }));
      const table = { columns: [], tableInstanceId: TableInstanceId, periodKey: PeriodKey, cellPermissions: {}, cellConfirmations: {} };
      const paging = { totalRows: rows.length, rowsetToken: 't1' };
      if (/\/tables\/\d+\/compact\?rows=\d+$/u.test(url)) {
        await tableRead;
        return json({
          ...compactSlice({ ...table, rows: rows.slice(0, pageRows) } as unknown as TableSliceDto),
          ...paging,
          paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows },
        });
      }
      if (/\/tables\/\d+\/rows\/by-keys$/u.test(url)) {
        await tableRead;
        const { rowKeys } = JSON.parse(String(init?.body)) as { rowKeys: string[] };
        const found = { ...table, rows: rows.filter((row) => rowKeys.includes(row.rowKey)) } as unknown as TableSliceDto;
        return json({ from: null, page: compactSlice(found), ...paging, rowsetChanged: false });
      }

      if (url.includes('/validation')) {
        return json(
          { title: 'Not found', status: 404, detail: 'not validated', errorCode: 'ECR-DOC-0404' },
          404,
        );
      }

      if (url.includes('/tables')) {
        return json([
          {
            allowsDynamicRows: false,
            maxDynamicRows: null,
            sheetCode: 'GEN',
            sheetDefId: 1,
            sheetNameL10n: { values: { en: 'General' } },
            sheetOrdinal: 0,
            tableCode: 'T1',
            tableDefId: 1,
            tableInstanceId: TableInstanceId,
            tableNameL10n: { values: { en: 'Table 1' } },
            tableOrdinal: 0,
          },
        ]);
      }

      if (url.includes(`/api/v1/documents/${String(DocumentId)}`)) {
        return json({
          businessKey: 'DOC-0007',
          createdAt: '2026-01-01T00:00:00Z',
          id: DocumentId,
          nameL10n: { values: {} },
          projectId: 1,
          sheetCount: 1,
          sheetStates: { GEN: 'Draft' },
        });
      }

      return json(null);
    }),
  );
}

function wrapper({ children }: { children: ReactNode }): JSX.Element {
  return <QueryClientProvider client={new QueryClient()}>{children}</QueryClientProvider>;
}

/**
 * The owner edited three cells, none managed to go out, the session dropped.
 *
 * ⚠ All three were entered with one row version — exactly as the editor saw them.
 * The only divergence is what will happen on the SERVER while the person
 * signs in again.
 */
async function loseThreeEdits(): Promise<void> {
  const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });

  const edits = [
    { rowKey: 'r1', columnCode: 'A', value: '5' },
    { rowKey: 'r2', columnCode: 'B', value: '6' },
    { rowKey: 'r3', columnCode: 'C', value: '7' },
  ];

  for (const edit of edits) {
    putPendingEdit(TableInstanceId, PeriodKey, { ...edit, isEmpty: false, baseVersion: BaseVersion });
  }

  await apiFetch(`/api/v1/documents/${String(DocumentId)}`).catch(() => undefined);

  // Page reload: memory vanishes.
  unmount();
  resetPending();
}

function show(entry: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={[entry]}>
        <QueryClientProvider client={client}>
          <Routes>
            <Route path="/login" element={<LoginPage />} />
            <Route path="/" element={<p>home</p>} />
            <Route path="/documents/:id" element={<DocumentPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

async function signIn(): Promise<void> {
  show('/login');

  fireEvent.change(await screen.findByLabelText('User name'), { target: { value: 'op' } });
  const password = document.querySelector('input[type="password"]');
  if (password === null) throw new Error('немає поля пароля');
  fireEvent.change(password, { target: { value: 'pw' } });
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }));
}

/** Storage keys related to the trail. */
function traceKeys(store: Storage): string[] {
  return Array.from({ length: store.length }, (_, i) => store.key(i) ?? '').filter((key) =>
    key.includes('lostEdits'),
  );
}

/** Mantine in jsdom is slow — the same threshold as in the document page suites. */
const SlowEnvTimeout = 400_000;
const SettleTimeout = 30_000;

/** Waits until the document page has actually appeared (its own action). */
async function documentShown(): Promise<void> {
  await screen.findByRole('button', { name: '⟦document.validate⟧' }, { timeout: SlowEnvTimeout });
}

beforeEach(() => {
  serverRows = null;
  pageRows = 200;
  tableRead = Promise.resolve();
  setLoginRedirect(() => {});
  window.history.replaceState(null, '', `/documents/${String(DocumentId)}`);
});

afterEach(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
  sessionStorage.clear();
  resetPending();
});

describe('відновлення незбережених правок після обриву сесії (ФВ-3.6)', () => {
  it(
    '401 → вхід → документ: правки повертаються, конфлікт названо окремо',
    async () => {
      stubServer(Owner);
      await loseThreeEdits();

      // ⛔ The trail lives in the tab (`sessionStorage`), not in the browser forever: it
      // now holds the ENTERED NUMBERS, not just their count.
      expect(traceKeys(localStorage)).toEqual([]);
      expect(traceKeys(sessionStorage)).toHaveLength(1);

      await signIn();

      // Sign-in offers to RESTORE, rather than reporting a loss.
      const offer = await screen.findByRole('alert');
      expect(offer.textContent).toContain(
        `⟦login.restoreEdits.text (count=3, documentId=${String(DocumentId)})⟧`,
      );

      fireEvent.click(screen.getByRole('button', { name: '⟦login.restoreEdits.continue⟧' }));

      await documentShown();

      // ✎ DOCUX L7: on the document page the offer is in the messages row (a decision is needed — always visible).
      const banner = await screen.findByTestId('notice-restore-edits', {}, { timeout: SettleTimeout });
      expect(banner.textContent).toContain('⟦document.restoreEdits.text (count=3)⟧');

      fireEvent.click(screen.getByRole('button', { name: '⟦document.restoreEdits.apply⟧' }));

      await screen.findByTestId('notice-restore-result', {}, { timeout: SettleTimeout });

      /*
       * ⛔ The main assertion: the edit became an ordinary unsaved change of the
       * document — the very one autosave will pick up. Not "the banner disappeared" and not
       * "the request went": the unsaved store is the place from which the edit
       * vanished on `401`.
       */
      const restored = pendingSlices();
      expect(restored).toHaveLength(1);
      expect(restored[0]?.tableInstanceId).toBe(TableInstanceId);
      expect(restored[0]?.periodKey).toBe(PeriodKey);
      expect(
        restored[0]?.edits.map((edit) => `${edit.rowKey}.${edit.columnCode}=${String(edit.value)}`).sort(),
      ).toEqual(['r1.A=5', 'r2.B=6']);

      // ⛔ The conflicting edit is NOT applied silently: it is named on screen — with a full list in the Status tab
      // (✎ DOCUX L7: "Details" of the summary in the messages row).
      fireEvent.click(screen.getByRole('button', { name: '⟦document.notices.details⟧' }));
      const conflicts = await screen.findAllByTestId('restore-edits-conflict', {}, { timeout: SettleTimeout });
      expect(conflicts).toHaveLength(1);
      expect(conflicts[0]?.textContent).toContain('r3');
      expect(conflicts[0]?.textContent).toContain('yours=7');

      // ⛔ The trail holds the conflicting value until the person answers; the answer spends it.
      expect(traceKeys(sessionStorage)).toHaveLength(1);
      fireEvent.click(screen.getByTestId('grid-conflict-discard'));
      expect(traceKeys(sessionStorage)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    '«Відхилити» на вході стирає слід — на документі пропонувати вже нічого',
    async () => {
      stubServer(Owner);
      await loseThreeEdits();
      await signIn();

      await screen.findByRole('alert');
      fireEvent.click(screen.getByRole('button', { name: '⟦login.restoreEdits.discard⟧' }));
      // ✎ fx-lost-edits-login-discard: стирає лише друга кнопка — з числом правок.
      fireEvent.click(await screen.findByRole('button', { name: '⟦login.restoreEdits.confirmDiscard (count=3)⟧' }));
      await screen.findByText('home');

      expect(traceKeys(sessionStorage)).toEqual([]);

      // ⚠ The proof is not in the store but on screen: we open the same document.
      //
      // ⛔ `cleanup()`, not `document.body.innerHTML = ''`: the latter leaves
      // `@testing-library` with containers that are no longer in the document, and its
      // own post-test cleanup fails with `NotFoundError` — every test in
      // this file "failed" exactly that way, proving nothing.
      cleanup();
      stubServer(Owner, true);
      show(`/documents/${String(DocumentId)}`);
      await documentShown();

      expect(screen.queryByTestId('notice-restore-edits')).toBeNull();
      expect(pendingSlices()).toHaveLength(0);
    },
    SlowEnvTimeout,
  );

  it(
    '«Відхилити» на документі стирає слід і нічого не повертає',
    async () => {
      stubServer(Owner);
      await loseThreeEdits();

      cleanup();
      stubServer(Owner, true);
      show(`/documents/${String(DocumentId)}`);
      await documentShown();

      await screen.findByTestId('notice-restore-edits', {}, { timeout: SettleTimeout });

      // ⛔ The refusal is next to the values, not in the one-line summary that does not show them.
      expect(screen.queryByRole('button', { name: '⟦document.restoreEdits.discard⟧' })).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: '⟦document.notices.details⟧' }));
      const values = await screen.findByTestId('restore-edits-values', {}, { timeout: SettleTimeout });
      expect(values.textContent).toBe('r1 · A: 5\nr2 · B: 6\nr3 · C: 7');
      fireEvent.click(screen.getByRole('button', { name: '⟦document.restoreEdits.discard⟧' }));

      await waitFor(() => {
        expect(screen.queryByTestId('notice-restore-edits')).toBeNull();
      });

      // ⛔ Dismissal is a refusal of the edits, not a postponement: the unsaved
      // store is empty, and the trail is spent.
      expect(pendingSlices()).toHaveLength(0);
      expect(traceKeys(sessionStorage)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'чужий слід не пропонується і не застосовується',
    async () => {
      stubServer(Owner);
      await loseThreeEdits();

      // The same computer, the same tab — a different person.
      cleanup();
      stubServer(Stranger, true);
      show(`/documents/${String(DocumentId)}`);
      await documentShown();

      expect(screen.queryByTestId('notice-restore-edits')).toBeNull();
      expect(pendingSlices()).toHaveLength(0);

      // ⚠ And the owner's trail is in place: someone else's session did not spend it.
      expect(traceKeys(sessionStorage)).toHaveLength(1);
    },
    SlowEnvTimeout,
  );

  it(
    'без незбережених правок 401 нічого не лишає',
    async () => {
      stubServer(Owner);
      const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
      await apiFetch(`/api/v1/documents/${String(DocumentId)}`).catch(() => undefined);
      unmount();

      await waitFor(() => {
        expect(traceKeys(sessionStorage)).toEqual([]);
      });
    },
    SettleTimeout,
  );
});

/** The owner edits `r1` and leaves the page (reload, another address) before the save is confirmed. */
function leaveWithUnconfirmedEdit(): void {
  const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
  putPendingEdit(TableInstanceId, PeriodKey, {
    rowKey: 'r1',
    columnCode: 'A',
    value: '5',
    isEmpty: false,
    baseVersion: BaseVersion,
  });

  window.dispatchEvent(new Event('beforeunload', { cancelable: true }));
  window.dispatchEvent(new Event('pagehide'));

  // The page is gone: memory vanishes.
  unmount();
  resetPending();
  cleanup();
}

describe('fx-e2e-grid-unload-leave: the answer to the last request was seen by nobody', () => {
  it(
    'the server did not accept it: the next open in the same tab offers the edit back',
    async () => {
      stubServer(Owner, true);
      leaveWithUnconfirmedEdit();

      show(`/documents/${String(DocumentId)}`);
      await documentShown();

      const banner = await screen.findByTestId('notice-restore-edits', {}, { timeout: SettleTimeout });
      expect(banner.textContent).toContain('⟦document.restoreEdits.text (count=1)⟧');

      fireEvent.click(screen.getByRole('button', { name: '⟦document.restoreEdits.apply⟧' }));
      await screen.findByTestId('notice-restore-result', {}, { timeout: SettleTimeout });
      expect(pendingSlices().flatMap((slice) => slice.edits.map((edit) => edit.value))).toEqual(['5']);
      expect(traceKeys(sessionStorage)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'the server accepted it: nothing is offered and the trace is gone',
    async () => {
      stubServer(Owner, true);
      leaveWithUnconfirmedEdit();
      expect(traceKeys(sessionStorage)).toHaveLength(1);

      serverRows = [{ rowKey: 'r1', rowVersion: 'SAVED=', cells: { A: '5' } }];
      show(`/documents/${String(DocumentId)}`);
      await documentShown();

      // ⛔ Mutation: do not compare with the server - the banner offers to restore a value that is already saved.
      await waitFor(() => expect(traceKeys(sessionStorage)).toEqual([]), { timeout: SettleTimeout });
      expect(screen.queryByTestId('notice-restore-edits')).toBeNull();
      expect(pendingSlices()).toHaveLength(0);
    },
    SlowEnvTimeout,
  );

  /** `A=5` goes to the server; before the answer the person types `B=7` in the same row and reloads the page. */
  async function leaveWithSecondEditInRow(): Promise<void> {
    const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
    const edit = { rowKey: 'r1', isEmpty: false, baseVersion: BaseVersion, before: null };
    putPendingEdit(TableInstanceId, PeriodKey, { ...edit, columnCode: 'A', value: '5' });
    scheduleAutosave();
    await waitFor(() =>
      expect(vi.mocked(fetch).mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(1),
    );
    putPendingEdit(TableInstanceId, PeriodKey, { ...edit, columnCode: 'B', value: '7' });

    window.dispatchEvent(new Event('beforeunload', { cancelable: true }));
    window.dispatchEvent(new Event('pagehide'));
    cancelAutosave();
    unmount();
    resetPending();
    cleanup();
  }

  async function restore(): Promise<void> {
    show(`/documents/${String(DocumentId)}`);
    await documentShown();
    await screen.findByTestId('notice-restore-edits', {}, { timeout: SettleTimeout });
    fireEvent.click(screen.getByRole('button', { name: '⟦document.restoreEdits.apply⟧' }));
    await screen.findByTestId('notice-restore-result', {}, { timeout: SettleTimeout });
  }

  const pendingValues = (): unknown[] =>
    pendingSlices().flatMap((slice) => slice.edits.map((edit) => [edit.columnCode, edit.value, edit.baseVersion]));

  it(
    'the row version was moved by the own save: the second edit of the row is restored, no conflict',
    async () => {
      stubServer(Owner, true);
      await leaveWithSecondEditInRow();
      serverRows = [{ rowKey: 'r1', rowVersion: 'SAVED=', cells: { A: '5' } }];

      await restore();

      // ⛔ Mutation: compare only versions - a conflict with oneself, and the value is not restored.
      expect(pendingValues()).toEqual([['B', '7', 'SAVED=']]);
      expect(traceKeys(sessionStorage)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'a value typed anew before "Restore" is not replaced by the old one; the other cell is restored',
    async () => {
      stubServer(Owner, true);
      const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
      const edit = { rowKey: 'r1', isEmpty: false, baseVersion: BaseVersion, before: null };
      putPendingEdit(TableInstanceId, PeriodKey, { ...edit, columnCode: 'A', value: '5' });
      putPendingEdit(TableInstanceId, PeriodKey, { ...edit, columnCode: 'B', value: '7' });
      window.dispatchEvent(new Event('beforeunload', { cancelable: true }));
      window.dispatchEvent(new Event('pagehide'));
      cancelAutosave();
      unmount();
      resetPending();
      cleanup();

      show(`/documents/${String(DocumentId)}`);
      await documentShown();
      await screen.findByTestId('notice-restore-edits', {}, { timeout: SettleTimeout });
      putPendingEdit(TableInstanceId, PeriodKey, { ...edit, columnCode: 'A', value: '8' });
      fireEvent.click(screen.getByRole('button', { name: '⟦document.restoreEdits.apply⟧' }));
      await screen.findByTestId('notice-restore-result', {}, { timeout: SettleTimeout });

      // ⛔ Mutation: put the trace over what is in the store - A is '5' again.
      expect(pendingValues()).toEqual([['A', '8', BaseVersion], ['B', '7', BaseVersion]]);
      expect(traceKeys(sessionStorage)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'someone else changed the cell: both values are shown, the trace waits for the answer, "Keep mine" writes',
    async () => {
      stubServer(Owner, true);
      await leaveWithSecondEditInRow();
      serverRows = [{ rowKey: 'r1', rowVersion: 'OTHER=', cells: { A: '5', B: '99' } }];

      await restore();
      expect(pendingValues()).toEqual([]);
      // ⛔ Mutation: erase the trace after "Restore" - the typed value is gone before anyone has seen it.
      expect(traceKeys(sessionStorage)).toHaveLength(1);

      fireEvent.click(screen.getByRole('button', { name: '⟦document.notices.details⟧' }));
      const conflict = await screen.findByTestId('restore-edits-conflict', {}, { timeout: SettleTimeout });
      expect(conflict.textContent).toContain('yours=7');
      expect(conflict.textContent).toContain('value=99');

      fireEvent.click(screen.getByTestId('grid-conflict-keep'));
      expect(pendingValues()).toEqual([['B', '7', 'OTHER=']]);
      expect(traceKeys(sessionStorage)).toEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'the edited rows are on pages never loaded: read by key, compared, named by the label or told apart by the key - never the whole table',
    async () => {
      const named = '0a1b2c3d4e5f60718293a4b5c6d70001';
      const bare = '0a1b2c3d4e5f60718293a4b5c6d70002';
      const other = '0a1b2c3d4e5f60718293a4b5c6d70003';
      const saved = '0a1b2c3d4e5f60718293a4b5c6d70004';
      stubServer(Owner, true);
      const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
      putPendingEdits(
        TableInstanceId,
        PeriodKey,
        [named, bare, other, saved].map((rowKey) => ({ rowKey, columnCode: 'A', value: '7', isEmpty: false, baseVersion: BaseVersion })),
      );
      window.dispatchEvent(new Event('beforeunload', { cancelable: true }));
      window.dispatchEvent(new Event('pagehide'));
      cancelAutosave();
      unmount();
      resetPending();
      cleanup();

      pageRows = 1;
      serverRows = [
        { rowKey: 'r1', rowVersion: BaseVersion, cells: { A: '1' } },
        { rowKey: named, rowVersion: 'OTHER=', cells: { A: '99' }, label: 'Flare stack' },
        { rowKey: bare, rowVersion: 'OTHER=', cells: { A: '98' } },
        { rowKey: other, rowVersion: 'OTHER=', cells: { A: '97' } },
        { rowKey: saved, rowVersion: 'SAVED=', cells: { A: '7' } },
      ];
      await restore();
      fireEvent.click(screen.getByRole('button', { name: '⟦document.notices.details⟧' }));
      const conflict = await screen.findByTestId('restore-edits-conflict', {}, { timeout: SettleTimeout });

      // ⛔ Mutation: look only at loaded rows - all four rows are "gone". The saved one is not offered at all.
      const text = conflict.textContent ?? '';
      for (const part of ['value=99', 'value=98', 'value=97', 'Flare stack', 'mark=0002', 'mark=0003']) expect(text).toContain(part);
      expect(text).not.toContain('0004');
      expect(text).not.toContain(bare);
      const urls = vi.mocked(fetch).mock.calls.map(([url]) => String(url));
      expect(urls.some((url) => /\/tables\/\d+(\/compact)?$/u.test(url))).toBe(false);
    },
    SlowEnvTimeout,
  );

  it(
    'a paste of 640 cells that was saved whole: no banner, nothing is reported as lost',
    async () => {
      stubServer(Owner, true);
      const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
      const rowKeys = Array.from({ length: 640 }, (_, index) => `p${String(index)}`);
      putPendingEdits(
        TableInstanceId,
        PeriodKey,
        rowKeys.map((rowKey) => ({ rowKey, columnCode: 'A', value: '5', isEmpty: false, baseVersion: BaseVersion })),
      );
      window.dispatchEvent(new Event('beforeunload', { cancelable: true }));
      window.dispatchEvent(new Event('pagehide'));
      cancelAutosave();
      unmount();
      resetPending();
      cleanup();
      expect(traceKeys(sessionStorage)).toHaveLength(1);

      serverRows = rowKeys.map((rowKey) => ({ rowKey, rowVersion: 'SAVED=', cells: { A: '5' } }));
      show(`/documents/${String(DocumentId)}`);
      await documentShown();

      // ⛔ Mutation: count what did not fit as lost - "only 0 of 140 changes were kept".
      await waitFor(() => expect(traceKeys(sessionStorage)).toEqual([]), { timeout: SettleTimeout });
      expect(screen.queryByTestId('notice-restore-edits')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'more values than the trace holds: the one-line notice and the result both say how many were not kept',
    async () => {
      stubServer(Owner, true);
      const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
      putPendingEdits(
        TableInstanceId,
        PeriodKey,
        Array.from({ length: 5100 }, (_, index) => ({
          rowKey: `p${String(index)}`,
          columnCode: 'A',
          value: '5',
          isEmpty: false,
          baseVersion: null,
        })),
      );
      window.dispatchEvent(new Event('beforeunload', { cancelable: true }));
      window.dispatchEvent(new Event('pagehide'));
      cancelAutosave();
      unmount();
      resetPending();
      cleanup();

      show(`/documents/${String(DocumentId)}`);
      await documentShown();
      const partial = '⟦document.restoreEdits.partial (count=5000, total=5100)⟧';

      // ⛔ Mutation: name it only in the details - "Restore" erases the trace, and 100 values are never mentioned.
      const offer = await screen.findByTestId('notice-restore-edits', {}, { timeout: SettleTimeout });
      expect(offer.textContent).toContain(partial);
      fireEvent.click(screen.getByRole('button', { name: '⟦document.restoreEdits.apply⟧' }));
      const result = await screen.findByTestId('notice-restore-result', {}, { timeout: SettleTimeout });
      expect(result.textContent).toContain(partial);
    },
    SlowEnvTimeout,
  );

  it(
    'the page is left while "Restore" is still reading the table: the trace stays, nothing goes to another document',
    async () => {
      stubServer(Owner, true);
      leaveWithUnconfirmedEdit();
      show(`/documents/${String(DocumentId)}`);
      await documentShown();
      await screen.findByTestId('notice-restore-edits', {}, { timeout: SettleTimeout });

      let answer = (): void => undefined;
      tableRead = new Promise((resolve) => {
        answer = resolve;
      });
      const reads = (): number => vi.mocked(fetch).mock.calls.filter(([url]) => /\/tables\/\d+/u.test(String(url))).length;
      const before = reads();
      fireEvent.click(screen.getByRole('button', { name: '⟦document.restoreEdits.apply⟧' }));
      await waitFor(() => expect(reads()).toBeGreaterThan(before));
      cleanup();
      answer();
      await new Promise((resolve) => setTimeout(resolve, 50));

      // ⛔ Mutation: do not check after the read - the trace is erased, the edits are in a store nobody shows.
      expect(traceKeys(sessionStorage)).toHaveLength(1);
      expect(pendingSlices()).toHaveLength(0);
    },
    SlowEnvTimeout,
  );
});
