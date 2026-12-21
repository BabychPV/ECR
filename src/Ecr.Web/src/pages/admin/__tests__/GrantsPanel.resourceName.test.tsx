import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, within, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { GrantsPanel } from '@/pages/admin/GrantsPanel';
import type { RoleView } from '@/api/types';
import { withTestDefaults } from '@/test/render';

/**
 * The resolved resource name column in the grants list (`Q-299`).
 *
 * ⛔ Before this card the administrator saw a bare `resourceId` and had no way
 * to find out which sheet/table/column it corresponds to. The server now
 * returns `resourceName` (`ListResourceGrantsHandler`), and this page must
 * SHOW it — three separate states that look nothing alike:
 * resolved (a code string), not resolved (`null` — an "orphaned" reference) and
 * not yet known (`undefined` — just added, the server has not seen it yet).
 */

/**
 * ✎ Here used to stand "~166s for ONE click on `Select`" and a stub of the whole
 * `@mantine/core`. The measurement was true, but the explanation was not: it is not
 * Mantine or floating-ui, but the mutual recursion of jsdom ↔ nwsapi on state
 * pseudo-classes (`:modal`/`:fullscreen`), which is triggered by the focus trap
 * of the dropdown. The recursion break lives in `src/test/setup.ts`; the same
 * click now costs milliseconds, so the stub is removed and the role is chosen in
 * a real `Select`.
 */

const SeededStrings: Record<string, string> = {
  'security.role': 'Role',
  'grants.pickRole': 'Pick a role',
  'grants.pickRoleHint': 'Pick a role hint',
  'grants.add': 'Add grant',
  'grants.saved': 'Saved',
  'grants.kind': 'Resource kind',
  'grants.resource': 'Resource id',
  'grants.resourceName': 'Resolved name',
  'grants.resourceNameUnknown': 'Not found — resource deleted or the id is wrong',
  'grants.level': 'Level',
  'grants.deny': 'Deny',
  'grants.remove': 'Remove',
  'grants.empty': 'Empty',
  'grants.emptyHint': 'Empty hint',
  'common.save': 'Save',
  // ⚠ `AsyncBoundary` shows this in the waiting state (`common.loading`) —
  // without it the row does not fail (`t()` returns a visible placeholder, does not throw
  // an exception), but the console complains on every run for nothing.
  'common.loading': 'Loading',
};

const Roles: RoleView[] = [
  {
    id: 10,
    code: 'Auditor',
    isActive: true,
    isBuiltIn: false,
    permissions: [],
    dangerousPermissions: [],
  },
];

const GrantsResponse = [
  { resourceKind: 'Sheet', resourceId: 501, level: 'Read', isDeny: false, resourceName: 'BS' },
  { resourceKind: 'Table', resourceId: 999, level: 'Write', isDeny: false, resourceName: null },
];

function stubFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return new Response(
          JSON.stringify({ languageCode: 'en', revision: 1, strings: SeededStrings }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }
      if (url.includes('/grants')) {
        return new Response(JSON.stringify(GrantsResponse), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify([]), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

beforeEach(() => {
  stubFetch();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderPanel() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <GrantsPanel roles={Roles} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/**
 * Chooses a role in a real `Select`: a click on the field opens the list, a click on
 * the option chooses it.
 *
 * ⚠ Options render in a portal outside the panel tree — hence `screen`.
 */
async function selectRole(name: string): Promise<void> {
  if (!Roles.some((r) => r.code === name)) {
    throw new Error(`Немає такої ролі в фікстурі: ${name}`);
  }

  fireEvent.click(screen.getByLabelText('Role'));
  fireEvent.click(await screen.findByRole('option', { name }));
}

describe('GrantsPanel: колонка розв\'язаної назви ресурсу (Q-299)', () => {
  it('показує розв\'язаний код для наявного ресурсу і явний стан для «осиротілого» посилання', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPanel();

    await screen.findByLabelText('Role');
    await selectRole('Auditor');

    // A resource the resolver found: the code is visible next to the numeric id.
    // ⚠ `findByText` itself throws if the element is absent — the additional
    // `expect(...).not.toBeNull()` checks the same, without the `jest-dom`
    // matcher, which this project deliberately does not wire in (the `SecurityPage`
    // tests alongside do the same).
    const resolved = await screen.findByText('BS');
    expect(resolved).not.toBeNull();

    // ⛔ Mutation proof: `null` is NOT an empty cell and not the code itself, but
    // a separate visible state. If the component showed `grant.resourceName`
    // directly without distinguishing `null`, this cell would be empty.
    const unknown = await screen.findByText('Not found — resource deleted or the id is wrong');
    expect(unknown).not.toBeNull();

    // Both states — in the same table, one row per grant.
    // ⚠ The numeric `resourceId` field is gone (audit U6: the resource is chosen
    // by name), so rows are counted by the resource kind field.
    const table = resolved.closest('table');
    expect(table).not.toBeNull();
    expect(within(table as HTMLElement).getByRole('textbox', { name: 'Resource kind 1' })).not.toBeNull();
    expect(within(table as HTMLElement).getByRole('textbox', { name: 'Resource kind 2' })).not.toBeNull();
    // ⚠ The hidden `<input type="hidden">` of the Mantine `Select` carries the id for the form —
    // that is not a display; there must be no visible field with a bare id.
    const visibleIds = within(table as HTMLElement)
      .queryAllByDisplayValue('501')
      .filter((el) => (el as HTMLInputElement).type !== 'hidden');
    expect(visibleIds).toHaveLength(0);
  });

  it('щойно доданий (ще не збережений) грант показує «—», а не вигадану назву чи помилку', async () => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    renderPanel();

    await screen.findByLabelText('Role');
    await selectRole('Auditor');

    await screen.findByText('BS');

    fireEvent.click(screen.getByRole('button', { name: 'Add grant' }));

    // ⛔ The new row has not yet gone through the server: neither a code nor
    // "Not found" — only a neutral dash until the draft is saved.
    const dashes = screen.getAllByText('—');
    expect(dashes.length).toBeGreaterThan(0);
  });
});
