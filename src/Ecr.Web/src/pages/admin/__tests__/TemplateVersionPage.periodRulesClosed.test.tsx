import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { Route, Routes } from 'react-router-dom';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';

/**
 * B149: "Period access rules" on the template version page - no write from a closed window.
 *
 * Probe (base 826f654e4, real page, `keepMounted`): the rules window is always mounted (`opened={periodRulesOpen}`),
 * both forms stay in place after closing. Double click - CLOSED (`loading={saving}` disables the buttons with the next
 * render; after creation the form is reset by key). Closed window - OPEN: the entered rule id stays, "Save"
 * is active - a click in the closed `Modal` sent `PUT /api/v1/template-versions/1/period-access-rules/7` after closing
 * (likewise "Add" - `POST …/period-access-rules`, "Delete" goes through `ConfirmModal` with protection in `shared/ui`).
 *
 * Mutation proof: remove `!periodRulesOpen ||` from `onSave` in `TemplateVersionPage.tsx` -> red
 * (`expected [ Array(1) ] to deeply equal []`).
 *
 * F13: the same for `onSubmit` of a new rule ("Add") and `onDelete` - each has its own test, red without its own
 * `!periodRulesOpen ||`. "Delete" of a closed window opens its OWN confirmation (`ConfirmModal` with `opened = true`),
 * so the `shared/ui` protection does not help there - only the `onDelete` protection remains.
 */

function structureDto(): unknown {
  return {
    isEditable: true,
    presentationRevision: 0,
    groupRules: [],
    templateVersionId: 1,
    sheets: [
      {
        id: 1, code: 'SHEET', nameL10n: { values: { en: 'Sheet' } }, isMandatory: true, isVisible: true, ordinal: 1, sheetGroup: null,
        tables: [{ id: 10, code: 'TBL', nameL10n: { values: { en: 'Table' } }, layoutKind: 'Static', maxDynamicRows: null, ordinal: 1, rowMode: 'Fixed', rows: [], columns: [] }],
      },
    ],
  };
}

function read(url: string): unknown {
  if (url.endsWith('/api/v1/me')) {
    return { userId: 0, userName: 'test', language: 'en', permissions: ['Template.View', 'Template.Edit', 'Template.Publish'], isSimulation: false, denies: [], grants: {} };
  }
  if (url.endsWith('/api/v1/languages')) return [{ code: 'en', nameNative: 'English', isDefault: true }];
  if (url.includes('/structure')) return structureDto();
  if (url.includes('/versions')) {
    return { items: [{ id: 1, version: '1.0', status: 'Draft', presentationRevision: 0, clonedFromVersionId: null, publishedAt: null }], nextCursor: null, totalCount: null };
  }

  return [];
}

beforeEach(() => {
  vi.stubGlobal(
    'ResizeObserver',
    class {
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
    },
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderPage(): void {
  renderKeepMounted(
    <Routes>
      <Route path="/admin/templates/:id/versions/:versionId" element={<TemplateVersionPage />} />
    </Routes>,
    '/admin/templates/1/versions/1',
  );
}

async function openRules(): Promise<void> {
  fireEvent.click(await screen.findByTestId('version-more'));
  fireEvent.click(await screen.findByRole('menuitem', { name: /periodRules\.title/ }));
  await screen.findByRole('dialog');
}

/** New rule form: the target is a sheet (without a target "Add" is blocked). Returns "Add". */
async function fillCreate(): Promise<HTMLElement> {
  const sheet = (await screen.findAllByRole('textbox', { name: /periodRules\.sheet/ }))[0]!;
  fireEvent.click(sheet);
  // ⚠ Not any `option`: the form's `NativeSelect` (rule kind etc.) also has `<option>` - only the sheet `Select` list.
  const list = await screen.findByRole('listbox', { hidden: true });
  fireEvent.click(within(list).getAllByRole('option', { hidden: true })[0]!);
  const add = screen.getByRole('button', { name: /periodRules\.add/ });
  await waitFor(() => {
    expect(add).toHaveProperty('disabled', false);
  });

  return add;
}

/** Close the rules window with Escape; `Modal` stays in the DOM (`keepMounted`). */
async function closeRules(): Promise<void> {
  fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });
  // ✎ G1 (tester 06.12): Esc with input asks "Discard unsaved changes?" - here the answer is "Discard".
  discardIfAsked();
  await waitFor(() => {
    expect(screen.queryByRole('dialog')).toBeNull();
  });
}

describe('B149: правила доступу до періоду — жодного запису з закритого вікна', () => {
  it('«Add» нового правила в закритому вікні (ще в DOM) нічого не шле', async () => {
    const server = holdWrites({ read });
    renderPage();
    await openRules();
    const add = await fillCreate();

    await closeRules();
    expect(add.isConnected).toBe(true);
    expect(add).toHaveProperty('disabled', false);
    fireEvent.click(add);
    await settle();
    expect(server.sent).toEqual([]);
  }, 60_000);

  it('«Delete» правила, підтверджене після закриття вікна правил, нічого не шле', async () => {
    const server = holdWrites({ read });
    renderPage();
    await openRules();
    fireEvent.change(await screen.findByRole('textbox', { name: /periodRules\.manageId/ }), { target: { value: '7' } });
    const remove = screen.getByRole('button', { name: /periodRules\.delete/ });
    await waitFor(() => {
      expect(remove).toHaveProperty('disabled', false);
    });

    await closeRules();
    // The closed window's button is still in the DOM and active: the click opens its OWN confirmation (its `opened` is true),
    // so the `ConfirmModal` protection (`if (opened)`) does not stop the write - only `!periodRulesOpen` in `onDelete` remains.
    expect(remove.isConnected).toBe(true);
    fireEvent.click(remove);
    const confirm = await screen.findByRole('dialog');
    fireEvent.click(within(confirm).getByRole('button', { name: /periodRules\.delete/ }));
    await settle();
    expect(server.sent).toEqual([]);
  }, 60_000);

  it('«Save» правила в закритому вікні (ще в DOM) нічого не шле', async () => {
    const server = holdWrites({ read });
    renderKeepMounted(
      <Routes>
        <Route path="/admin/templates/:id/versions/:versionId" element={<TemplateVersionPage />} />
      </Routes>,
      '/admin/templates/1/versions/1',
    );

    fireEvent.click(await screen.findByTestId('version-more'));
    fireEvent.click(await screen.findByRole('menuitem', { name: /periodRules\.title/ }));
    fireEvent.change(await screen.findByRole('textbox', { name: /periodRules\.manageId/ }), { target: { value: '7' } });
    const save = screen.getByRole('button', { name: /periodRules\.save/ });
    await waitFor(() => {
      expect(save).toHaveProperty('disabled', false);
    });

    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });

    // ✎ G1 (tester 06.12): Esc with input asks "Discard unsaved changes?" - here the answer is "Discard".

    discardIfAsked();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });

    expect(save.isConnected).toBe(true);
    expect(save).toHaveProperty('disabled', false);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual([]);
  }, 60_000);
});

/** Dialog shell (`dialogGuard.tsx`): after Esc with input - a question; "Discard" closes the window. */
function discardIfAsked(): void {
  const discard = screen.queryByTestId('dialog-discard-confirm');
  if (discard !== null) fireEvent.click(discard);
}
