import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { act, cleanup, render, screen, fireEvent, within, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';
import { testTheme } from '@/test/render';

/**
 * WCAG 2.4.3: lazy `ReasonModal` / `ConfirmModal` of the version constructor (D-132) - clicked EARLIER than the chunk arrived.
 *
 * ⛔ Scenario: "More" -> "Withdraw from use", and the dialog's `import()` is still in flight. The menu item fades together with the menu, focus
 * falls to `BODY`, and only THEN the chunk arrives - `useRestoreFocus` inside the modal remembers `BODY`, i.e. nothing,
 * and after closing the focus stayed on `BODY`. The chunk is held by a `vi.mock` with a gate - the dialog can mount only after
 * `open()`; the gate opens once per file, so one test per module.
 *
 * Mutation proof: remove `useRestoreFocus(deprecating)` from `TemplateVersionPage` - the first test is red. The second
 * ("Delete sheet", a button that stays in focus) - a guard of the modal's own hook: remove
 * `useRestoreFocus(opened, returnFocusTo)` from `ConfirmModal` - the second is red.
 *
 * ⚠ The catalog is not loaded: `t()` gives `⟦key⟧`.
 *
 * ⚠ The gate is `use(promise)` in the replaced component, NOT `await` in the `vi.mock` factory: the code itself preloads the chunk
 * (`preloadDialogs`, already in the first test), and a second `import()` of the same module while the factory is still waiting was served by vitest as the real module - the dialog
 * appeared immediately (CI 40107107198). For React this is the same state as a chunk in flight: the `Suspense` boundary shows
 * `fallback={null}`, the component mounts already open only after `open()`.
 */
const chunks = vi.hoisted(() => {
  const gate = (): { ready: Promise<void>; open: () => void; loaded: boolean } => {
    let release: () => void = () => undefined;
    const ready = new Promise<void>((resolve) => {
      release = resolve;
    });

    return { ready, open: () => release(), loaded: false };
  };

  return { reason: gate(), confirm: gate() };
});

// ⚠ `ReasonModal` is also gated with `use(promise)`, not `await chunks.reason.ready` in the factory. With a waiting factory the test
// depended on order (job `shuffle`, seed 23107): when "Delete sheet" ran first, its page had already started
// `preloadDialogs`, and by the click in "Withdraw" the dialog's `import()` returned the real module - the dialog was on screen BEFORE
// `open()` (`expected <section …> to be null`, row "No dialog yet"). The gate in the component does not depend on
// when and by which `import()` the module arrived.
vi.mock('@/shared/ui/ReasonModal', async (importOriginal) => {
  const { createElement, use } = await import('react');
  const actual = await importOriginal<typeof import('@/shared/ui/ReasonModal')>();
  function LateReason(props: Parameters<typeof actual.ReasonModal>[0]): ReturnType<typeof actual.ReasonModal> {
    use(chunks.reason.ready);

    return createElement(actual.ReasonModal, props);
  }

  return { ...actual, ReasonModal: LateReason };
});
// ⚠ `ConfirmModal` - gated with `use(promise)`, not `await` in the factory: see the note below.
vi.mock('@/shared/ui/ConfirmModal', async (importOriginal) => {
  const { createElement, use } = await import('react');
  const actual = await importOriginal<typeof import('@/shared/ui/ConfirmModal')>();
  function LateConfirm(props: Parameters<typeof actual.ConfirmModal>[0]): ReturnType<typeof actual.ConfirmModal> {
    use(chunks.confirm.ready);

    return createElement(actual.ConfirmModal, props);
  }

  chunks.confirm.loaded = true;

  return { ...actual, ConfirmModal: LateConfirm };
});

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function stubFetch(status: 'Draft' | 'Published'): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/me')) {
        return json({
          userId: 0,
          userName: 'test',
          language: 'en',
          permissions: ['Template.View', 'Template.Edit', 'Template.Publish'],
          isSimulation: false,
        });
      }
      if (url.includes('/structure')) {
        return json({
          isEditable: status === 'Draft',
          presentationRevision: 0,
          groupRules: [],
          templateVersionId: 1,
          sheets: [
            {
              id: 1,
              code: 'SHEET',
              nameL10n: { values: { en: 'Sheet' } },
              isMandatory: true,
              isVisible: true,
              ordinal: 1,
              sheetGroup: null,
              tables: [],
            },
          ],
        });
      }
      if (url.includes('/versions?limit=')) {
        return json({
          items: [{ id: 1, version: '1.0', status, presentationRevision: 0, clonedFromVersionId: null, publishedAt: null }],
          nextCursor: null,
          totalCount: null,
        });
      }

      return json([]);
    }),
  );
}

function renderPage(entry: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[entry]}>
          <Routes>
            <Route path="/admin/templates/:id/versions/:versionId" element={<TemplateVersionPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** The chunk arrived -> "Cancel" -> the dialog is gone. */
async function releaseThenCancel(release: () => void): Promise<void> {
  // No dialog yet: the chunk has not arrived, but the "open" state is already set.
  expect(screen.queryByRole('dialog')).toBeNull();
  release();
  const dialog = await screen.findByRole('dialog');
  await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));

  fireEvent.click(within(dialog).getByRole('button', { name: '⟦common.cancel⟧' }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
}

beforeEach(() => {
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe() {}
      unobserve() {}
      disconnect() {}
    },
  );
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('TemplateVersionPage: фокус після закриття лінивого діалогу, коли чанк запізнився', () => {
  it('«More» → «Withdraw from use»: меню згасло до приїзду чанка — фокус на кнопці «More», а не на BODY', async () => {
    stubFetch('Published');
    renderPage('/admin/templates/1/versions/1');

    const more = await screen.findByTestId('version-more');
    more.focus();
    fireEvent.click(more);
    const item = await screen.findByRole('menuitem', { name: '⟦version.deprecate⟧' });
    item.focus();
    fireEvent.click(item);
    await waitFor(() => expect(screen.queryByRole('menuitem', { name: '⟦version.deprecate⟧' })).toBeNull());

    await releaseThenCancel(chunks.reason.open);

    await waitFor(() => expect(document.activeElement).toBe(more));
  }, 30_000);

  it('«Delete sheet»: фокус повертається на кнопку видалення', async () => {
    stubFetch('Draft');
    renderPage('/admin/templates/1/versions/1?node=s:SHEET');

    const remove = await screen.findByRole('button', { name: '⟦sheets.delete⟧' });
    remove.focus();
    // ⛔ The race that made the test "flicker" (CI 40113614883, 40110453615): the code itself preloads the chunk, and while the async factory of
    // `vi.mock` is still running, a second `import()` of the same module (from `lazy` after the click; `preloadDialogs`) is served by vitest as the REAL module -
    // the drawer appeared immediately, without the gate. So we click only when the preload has already produced the replaced module.
    await waitFor(() => expect(chunks.confirm.loaded).toBe(true));
    // One more macrotask - so that vitest has time to put the finished module into the registry.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    fireEvent.click(remove);
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    await releaseThenCancel(chunks.confirm.open);

    await waitFor(() => expect(document.activeElement).toBe(remove));
  }, 30_000);
});
