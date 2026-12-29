import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { fireEvent, render, renderHook, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { JSX, ReactNode } from 'react';
import { apiFetch, setLoginRedirect } from '@/api/client';
import { useDocumentPending } from '@/features/grid/documentPending';
import { putPendingEdit, resetPending } from '@/features/grid/pendingStore';
import { peekLostEdits } from '@/features/grid/lostEdits';
import { seedSlice } from '@/features/grid/paging/__tests__/paging.fixtures';
import type { TableSliceDto } from '@/api/types';
import { LoginPage } from '@/pages/LoginPage';

/**
 * The session broke (`401`) with unsaved edits → after login the person sees
 * an OFFER to restore them.
 *
 * ⚠ The test deliberately goes only through the product's public paths: `useDocumentPending`
 * (like `DocumentPage`), `apiFetch` (a real `401`), `LoginPage` (a real
 * submit). No direct reading of the store — otherwise the mutation "write to
 * `localStorage`" would slip past.
 *
 * ⚠ Exactly the behaviour of the LOGIN PAGE remains here. The full path "401 → login →
 * document → the edit is back in the unsaved store" is proved by
 * `restoreEdits.test.tsx`: it mounts a real `DocumentPage` and costs
 * accordingly.
 */

const Owner = 42;
const Stranger = 43;
const DocumentId = 7;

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

/** Network: `401` on any API until the session is opened by login; `/me` — `meUserId`. */
function stubServer(meUserId: number): void {
  const language = `lost-${String(++lang)}`;
  localStorage.setItem('uiLanguage', language);
  let signedIn = false;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': 'application/json' },
        });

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
        signedIn = true;
        return new Response(null, { status: 204 });
      }
      if (!signedIn) return new Response(null, { status: 401 });
      if (url.endsWith('/api/v1/me')) return json({ userId: meUserId, userName: 'x' });

      throw new Error(`Непередбачений запит: ${url}`);
    }),
  );
}

function wrapper({ children }: { children: ReactNode }): JSX.Element {
  return <QueryClientProvider client={new QueryClient()}>{children}</QueryClientProvider>;
}

/** Owner `Owner` edited the document, three cells did not make it out, the session dropped. */
async function loseThreeEdits(): Promise<void> {
  const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });

  for (const column of ['A', 'B', 'C']) {
    putPendingEdit(1, 202609, {
      rowKey: 'r1',
      columnCode: column,
      value: '5',
      isEmpty: false,
      baseVersion: 'AAA=',
    });
  }

  await apiFetch('/api/v1/documents/7').catch(() => undefined);

  // Page reload: memory disappears.
  unmount();
  resetPending();
}

async function signIn(): Promise<void> {
  render(
    <MantineProvider>
      <MemoryRouter initialEntries={['/login']}>
        <Routes>
          <Route path="/login" element={<LoginPage />} />
          <Route path="/" element={<p>home</p>} />
          <Route path="/documents/:id" element={<p>document page</p>} />
        </Routes>
      </MemoryRouter>
    </MantineProvider>,
  );

  fireEvent.change(await screen.findByLabelText('User name'), { target: { value: 'op' } });
  const password = document.querySelector('input[type="password"]');
  if (password === null) throw new Error('немає поля пароля');
  fireEvent.change(password, { target: { value: 'pw' } });
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }));
}

beforeEach(() => {
  setLoginRedirect(() => {});
  window.history.replaceState(null, '', `/documents/${String(DocumentId)}`);
});

afterEach(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
  sessionStorage.clear();
  resetPending();
});

describe('незбережені правки при обриві сесії', () => {
  it('401 з незбереженими правками → після входу пропонують повернути 3 зміни', async () => {
    stubServer(Owner);
    await loseThreeEdits();

    // ⛔ The trace is in the tab (`sessionStorage`), not in the browser forever.
    const keys = (store: Storage): string[] =>
      Array.from({ length: store.length }, (_, i) => store.key(i) ?? '');
    expect(keys(localStorage).filter((key) => key.includes('lostEdits'))).toEqual([]);
    expect(keys(sessionStorage).filter((key) => key.includes('lostEdits'))).toHaveLength(1);

    await signIn();

    const alert = await screen.findByRole('alert');
    // ⚠ There are deliberately no `login.restoreEdits.*` strings in the test catalogue (the seed
    // is added by the integrator): `t()` shows the key `⟦…⟧` together with the parameters, and
    // they are what proves that THREE changes in THIS document are offered.
    expect(alert.textContent).toContain(
      `⟦login.restoreEdits.text (count=3, documentId=${String(DocumentId)})⟧`,
    );

    // Returns to the document the user was redirected from.
    fireEvent.click(screen.getByRole('button', { name: '⟦login.restoreEdits.continue⟧' }));
    expect(await screen.findByText('document page')).toBeDefined();
  });

  /*
   * ⛔ The trace is NOT consumed by showing it. While it carried only a fact, showing it once
   * was right — nothing more was done with it. Now it holds the edits themselves,
   * and erasing it at login would destroy them exactly at the moment the person agreed to restore
   * them: `DocumentPage` would find nothing.
   */
  it('перехід на документ сліду не витрачає', async () => {
    stubServer(Owner);
    await loseThreeEdits();
    await signIn();
    await screen.findByRole('alert');
    fireEvent.click(screen.getByRole('button', { name: '⟦login.restoreEdits.continue⟧' }));
    await screen.findByText('document page');
    document.body.innerHTML = '';

    stubServer(Owner);
    await signIn();
    expect(await screen.findByRole('alert')).toBeDefined();
  });

  it('«Відхилити» стирає слід — удруге не пропонують', async () => {
    stubServer(Owner);
    await loseThreeEdits();
    await signIn();
    await screen.findByRole('alert');
    fireEvent.click(screen.getByRole('button', { name: '⟦login.restoreEdits.discard⟧' }));

    // ✎ fx-lost-edits-login-discard: один клік нічого не стирає — спершу скільки правок і в якому документі.
    const question = await screen.findByTestId('login-discard-confirm');
    expect(question.textContent).toContain(`⟦login.restoreEdits.confirm (count=3, documentId=${String(DocumentId)})⟧`);
    expect(window.sessionStorage.length + window.localStorage.length).toBeGreaterThan(0);
    fireEvent.click(screen.getByRole('button', { name: '⟦login.restoreEdits.keep⟧' }));
    expect(screen.queryByTestId('login-discard-confirm')).toBeNull();
    expect(screen.getByRole('button', { name: '⟦login.restoreEdits.continue⟧' })).toBeDefined();

    fireEvent.click(screen.getByRole('button', { name: '⟦login.restoreEdits.discard⟧' }));
    fireEvent.click(await screen.findByRole('button', { name: '⟦login.restoreEdits.confirmDiscard (count=3)⟧' }));
    await screen.findByText('home');
    document.body.innerHTML = '';

    stubServer(Owner);
    await signIn();
    expect(await screen.findByText('home')).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('інший користувач на тому ж комп’ютері не бачить чужої втрати', async () => {
    stubServer(Owner);
    await loseThreeEdits();

    stubServer(Stranger);
    await signIn();

    expect(await screen.findByText('home')).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
    expect(document.body.textContent).not.toContain('login.restoreEdits');
  });

  it('без незбережених правок 401 нічого не лишає', async () => {
    stubServer(Owner);
    const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), { wrapper });
    await apiFetch('/api/v1/documents/7').catch(() => undefined);
    unmount();

    expect(sessionStorage.length).toBe(0);
  });

  /*
   * ⛔ G1-08: the edit's `baseVersion` is the version at the moment of input, not of sending. An edit
   * over the OWN successful save of the same row (cache already `BBB=`) after login
   * would look like "someone else's change" and `planRestore` would throw it out as a conflict.
   */
  describe('G1-08: версія рядка в сліді', () => {
    function cachedSlice(rowVersion: string, cellA: unknown): TableSliceDto {
      return {
        tableInstanceId: 1,
        periodKey: 202609,
        columns: [],
        rows: [
          { rowKey: 'r1', ordinal: 1, rowKind: 'Static', label: null, rowVersion, cells: { A: cellA }, isOrphaned: false },
        ],
        cellPermissions: {},
        cellConfirmations: {},
      } as unknown as TableSliceDto;
    }

    async function lose(slice: TableSliceDto): Promise<void> {
      const client = new QueryClient();
      // ✎ Paging: the rows the grid has loaded (frame + page).
      seedSlice(client, slice);
      const { unmount } = renderHook(() => useDocumentPending(DocumentId, Owner), {
        wrapper: ({ children }: { children: ReactNode }): JSX.Element => (
          <QueryClientProvider client={client}>{children}</QueryClientProvider>
        ),
      });
      putPendingEdit(1, 202609, {
        rowKey: 'r1',
        columnCode: 'A',
        value: '9',
        isEmpty: false,
        baseVersion: 'AAA=',
        before: '4',
      });
      await apiFetch('/api/v1/documents/7').catch(() => undefined);
      unmount();
    }

    it('рядок піднявся власним збереженням → у слід їде остання відома версія', async () => {
      stubServer(Owner);
      await lose(cachedSlice('BBB=', '4'));

      const edit = peekLostEdits(Owner)?.slices[0]?.edits[0];
      expect(edit?.baseVersion).toBe('BBB=');
    });

    it('чужа зміна тієї самої комірки → версія лишається старою (конфлікт чесний)', async () => {
      stubServer(Owner);
      await lose(cachedSlice('BBB=', '77'));

      const edit = peekLostEdits(Owner)?.slices[0]?.edits[0];
      expect(edit?.baseVersion).toBe('AAA=');
    });
  });
});
