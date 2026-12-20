import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { Profiler, type ComponentProps, type JSX } from 'react';
import { render, screen, fireEvent, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { UiStringsPage } from '../UiStringsPage';
import { testTheme } from '@/test/render';

/**
 * Live defect (2026-09-24, measured on the stand): typing in "Filter by key" on
 * `/admin/ui-strings` - up to 227 ms per character (dev). Cause: the filter
 * was applied synchronously, and every keystroke in THE SAME render as
 * the field update repainted the catalog table (up to 100 rows).
 *
 * ⚠ Two assertions, and each fails separately:
 * 1. there is a commit where the field already carries the new character and the table has NOT
 *    rendered yet - i.e. the field does not wait for the table (`useDeferredValue` + `memo`);
 * 2. after the table catches up, the rows are exactly those matching
 *    the filter (case-insensitive), and the counter agrees with them.
 *
 * ⛔ Mutation proof: filter from `filter` instead of `deferredFilter` (or without
 * `memo` on `UiStringsTable`) - the table renders in every commit together with
 * the field, and (1) is red.
 */

const renders = vi.hoisted(() => ({ table: 0 }));

vi.mock('@mantine/core', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@mantine/core')>();
  const Real = actual.Table;

  function SpyTable(props: ComponentProps<typeof Real>): JSX.Element {
    renders.table += 1;
    return <Real {...props} />;
  }

  return { ...actual, Table: Object.assign(SpyTable, Real) };
});

const Strings: Record<string, string> = {
  'security.role': 'Role',
  'security.roles': 'Roles',
  'security.users': 'Users',
  'sources.never': 'Never',
  'uiStrings.title': 'Interface texts',
  'common.save': 'Save',
};

interface Commit {
  value: string;
  tableRenders: number;
}

let commits: Commit[] = [];

beforeEach(() => {
  commits = [];
  renders.table = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const body = url.includes('/api/v1/languages')
        ? [{ code: 'en', nameNative: 'English' }]
        : url.includes('/me')
          ? { userId: 0, userName: 'test', language: 'en', permissions: [], isSimulation: false }
          : url.includes('/coverage')
            ? { languages: [] }
            : { languageCode: 'en', revision: 1, strings: Strings };

      return new Response(JSON.stringify(body), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

/** The "Filter by key" field (label is an untranslated key: the interface catalog is not brought up here). */
function filterInput(): HTMLInputElement {
  return screen.getByLabelText(/uiStrings\.filter/) as HTMLInputElement;
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/ui-strings']}>
          {/* ⚠ `onRender` is called in the commit phase, when the DOM is already updated:
              here we see what exactly the human saw in this frame. */}
          <Profiler
            id="page"
            onRender={() => {
              const field = screen.queryByLabelText(/uiStrings\.filter/) as HTMLInputElement | null;
              commits.push({ value: field?.value ?? '', tableRenders: renders.table });
            }}
          >
            <UiStringsPage />
          </Profiler>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function shownKeys(): string[] {
  const table = screen.getByRole('table');

  return within(table)
    .getAllByRole('row')
    .slice(1)
    .map((row) => within(row).getAllByRole('cell')[0]?.textContent ?? '');
}

describe('UiStringsPage: «Filter by key» не чекає перерендеру таблиці', () => {
  it('поле оновлюється в коміті без рендеру таблиці, а таблиця наздоганяє правильними рядками', async () => {
    show();
    await screen.findByText('security.role');

    let value = '';
    for (const ch of 'SECURITY.R') {
      value += ch;
      const before = renders.table;
      const from = commits.length;

      fireEvent.change(filterInput(), { target: { value } });

      // (1) There is a commit where the field already carries `value` and the table has not rendered yet.
      const urgent = commits.slice(from).find((commit) => commit.value === value);
      expect(urgent, `коміт із полем «${value}»`).toBeDefined();
      expect(urgent?.tableRenders, `таблиця в терміновому коміті «${value}»`).toBe(before);
    }

    // (2) The table caught up - and shows exactly the filtered rows.
    expect(filterInput().value).toBe('SECURITY.R');
    expect(shownKeys()).toEqual(['security.role', 'security.roles']);
    expect(screen.getByTestId('ui-strings-count').textContent).toBe('2 / 2');

    fireEvent.change(filterInput(), { target: { value: 'users' } });
    expect(shownKeys()).toEqual(['security.users']);
  });
});
