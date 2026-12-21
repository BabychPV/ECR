import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider, Group } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';

/**
 * Audit of Stage 3, lane "Documents core" (`lane3-workflow-buttons-not-grouped`,
 * a human finding with a screenshot of the document page): the action panel in the header
 * (`DocumentPage.tsx`) is ONE `Group` that carries Period/Validate/Import/Export
 * and nests `<SheetActions>`. Before this fix `SheetActions` itself wrapped
 * its buttons in a SEPARATE `<Group>` — a nested Group in a flex container
 * behaves as ONE line-wrapping element, so the row broke unevenly
 * depending on how many buttons are shown (the rights/state of the sheet differ for
 * each user).
 *
 * ⚠ The test mounts `SheetActions` in the SAME way as `DocumentPage.tsx`
 * — inside one outer `Group` next to an "other" button — and
 * checks the DOM STRUCTURE: exactly one `Group` for the whole panel (not two
 * nested), and the `Divider` is a direct neighbour of the workflow buttons inside
 * THE SAME `Group`, not of its own container.
 */

/**
 * ⚠ The project grant goes INTO THE PROFILE together with the rights (F9): the server closes the workflow
 * BY GRANT LEVEL (`EditRules.CanSubmit` — threshold `GrantLevel.Submit`),
 * not by a named right, so without a grant the "Submit" button no longer exists — and
 * this file, which checks the panel MARKUP, must first make sure the
 * button appears at all. The threshold as such is proven by
 * `SheetActions.workflowGrant.test.tsx`, not this file.
 */
function currentUser(permissions: string[]) {
  return {
    denies: [],
    grants: { 'Project:7': 'Manage' },
    isSimulation: false,
    language: 'en',
    mustChangePassword: false,
    permissions,
    simulatedForUserId: null,
    userId: 9,
    userName: 'tester',
  };
}

function mockFetch(permissions: string[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(currentUser(permissions)), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function show(permissions: string[], state: string): void {
  mockFetch(permissions);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  // ⚠ The document summary is in the cache under the same key that
  // `DocumentPage` holds: `SheetActions` takes `projectId` from there for the
  // grant decision and makes no request of its own.
  client.setQueryData(['document', 1, 202601], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: 1,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: {},
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        {/* ⚠ The same skeleton as `DocumentPage.tsx`: ONE outer `Group`
            carries the "other" (non-workflow) button and nests `<SheetActions>`. */}
        <Group gap="xs" data-testid="actions-bar">
          <button type="button">Validate</button>
          <SheetActions documentId={1} sheetDefId={2} periodKey={202601} state={state} />
        </Group>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: кнопки — прямі елементи батьківського Group, не вкладений контейнер', () => {
  it('є бодай одна дія робочого процесу (Draft → Submit) — рівно ОДИН Group на всю панель', async () => {
    show(['Document.View'], 'Draft');

    await screen.findByRole('button', { name: /submit/i });

    // ⛔ Mutation proof: before the fix there were TWO `.mantine-Group-root`
    // (the outer one from the test + SheetActions' own Group) — RED. Exactly one
    // means the workflow buttons are direct flex children of the OUTER
    // Group, not of a nested one.
    const groups = document.querySelectorAll('.mantine-Group-root');
    expect(groups).toHaveLength(1);
  });

  it('є бодай одна дія робочого процесу — Divider стоїть ПОРУЧ із кнопками в тому самому Group', async () => {
    show(['Document.View'], 'Draft');

    const submitButton = await screen.findByRole('button', { name: /submit/i });
    const bar = screen.getByTestId('actions-bar');
    const divider = bar.querySelector('.mantine-Divider-root');

    expect(divider).not.toBeNull();

    // ⚠ The divider and the button are BOTH direct children of the panel, not children of each
    // other: proves there is no wrapper layer between them.
    expect(divider?.parentElement).toBe(bar);
    expect(submitButton.parentElement).toBe(bar);
  });

  it('жодної дії робочого процесу не дозволено (Auditor, Approved) — Divider не рендериться взагалі', async () => {
    show([], 'Approved');

    await waitFor(() => expect(document.querySelectorAll('.mantine-Divider-root')).toHaveLength(0));

    // ⚠ There is also no "extra tail": exactly one Group (the outer), as in
    // the previous case.
    expect(document.querySelectorAll('.mantine-Group-root')).toHaveLength(1);
  });
});
