import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TemplatesPage } from '@/pages/admin/TemplatesPage';
import { testTheme } from '@/test/render';

/**
 * What the templates screen gained from the move to the suite's `DataTable` — and what must
 * NOT have changed in the process.
 *
 * ⛔ The raw `<Table striped className="ecr-sticky-head">` had no sorting
 * AT ALL: its `<Table.Th>` had neither a button nor `aria-sort`, so the «Code»
 * column could not be ordered either with a mouse or with a screen reader. This is exactly what
 * is guarded here — on the unchanged file the first description fails on there being no button in
 * the header.
 *
 * ⛔ The second claim is more important than the first, although it looks smaller. Versions
 * were taken as `versionQueries[index]` — BY THE POSITION of the row in the server array. While the
 * row order is unchanged, this works; as soon as the header started to reorder rows,
 * the same formula would give a row SOMEONE ELSE'S versions, and the link would lead to a version
 * of another template. A data defect, not a markup one: on screen it looks like an
 * ordinary link.
 *
 * ⚠ The catalog is not loaded in tests, so `t()` honestly returns `⟦key⟧`. The closing
 * bracket in the regexp is required: without it `⟦templates.code⟧` cannot be told apart from
 * `⟦templates.codeHint⟧` of the create dialog.
 */

/**
 * ⚠ The order in the array is NOT alphabetical: `BRAVO` is returned first. Otherwise
 * «sorted ascending» would not differ from «as it came from the server», and
 * the first click on the header would prove nothing.
 */
const templates = {
  items: [
    { id: 7, code: 'BRAVO', versionCount: 1, documentCount: 0, isArchived: false },
    { id: 3, code: 'ALPHA', versionCount: 1, documentCount: 0, isArchived: false },
  ],
  nextCursor: null,
  totalCount: 2,
};

/**
 * Versions are DIFFERENT for each template — and this is not fixture decoration.
 *
 * ⚠ The version number, its identifier and the revision coincide nowhere, so
 * mixed-up lists are visible from any cell: `9.9 · r2` next to `BRAVO`
 * means the row took someone else's response.
 *
 * ⚠ BR-07: now this is ONE batch response (`TemplateVersionsForTemplate[]`,
 * `GET /api/v1/templates/versions?ids=...`), not a page for each template
 * separately — the shape `{templateId, versions}` replaced `{items, nextCursor,
 * totalCount}` per-template.
 */
const versionsByTemplate: Record<string, { id: number; version: string; status: string; presentationRevision: number }[]> = {
  '7': [{ id: 70, version: '1.0', status: 'Published', presentationRevision: 1 }],
  '3': [{ id: 30, version: '9.9', status: 'Draft', presentationRevision: 2 }],
};

/** What `GET /api/v1/templates` answers: a list, empty, or a failure. */
type TemplatesReply = { kind: 'list' } | { kind: 'empty' } | { kind: 'fail' };

function mockApi(reply: TemplatesReply): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      const json = (body: unknown, status = 200, type = 'application/json'): Response =>
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } });

      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions: [],
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }

      // ⚠ The order of branches is significant: the batch versions address CONTAINS
      // `/api/v1/templates` as a prefix. The reverse order would return the list of
      // templates in response to a versions request — and the test would fail for a reason
      // other than the one it checks.
      //
      // ⚠ BR-07: one request for the WHOLE visible list (`?ids=7&ids=3`), not one
      // per template — the response here is built from all the `ids=` of the request line,
      // not from one captured path segment.
      if (/\/api\/v1\/templates\/versions(\?|$)/.test(url)) {
        const ids = [...url.matchAll(/[?&]ids=(\d+)/g)].map((m) => m[1] ?? '');

        return json(ids.map((id) => ({ templateId: Number(id), versions: versionsByTemplate[id] ?? [] })));
      }

      if (url.includes('/api/v1/templates')) {
        if (reply.kind === 'fail') {
          return json(
            {
              status: 500,
              title: 'Template catalogue is unavailable',
              detail: 'Template catalogue is unavailable',
              // ⛔ The code is from the catalog (`Ecr.Domain/Errors/ErrorCodes.cs`), and specifically
              // a system one. A plausible domain code makes the guard
              // `ClientErrorCodeTests` fail: it reads ALL of `src/Ecr.Web/src` and does not tell a test
              // from the product, and a «templates, 500» family does not exist —
              // five-hundred codes in the catalog are system ones only.
              errorCode: 'ECR-SYS-0500',
              correlationId: 'c-templates-1',
            },
            500,
            'application/problem+json',
          );
        }

        return json(
          reply.kind === 'empty'
            ? { items: [], nextCursor: null, totalCount: 0 }
            : templates,
        );
      }

      return json(null);
    }),
  );
}

function show(reply: TemplatesReply): void {
  mockApi(reply);

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <TemplatesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/**
 * Template codes in the order in which they are drawn.
 *
 * ⚠ The FIRST cell of each body row is read, not the text of the whole table:
 * order is a sequence of rows, and a check via the table's `textContent`
 * would stay green on any permutation of columns.
 */
function codes(table: HTMLElement): string[] {
  return within(table)
    .getAllByRole('row')
    .slice(1)
    .map((row) => (row.querySelector('td')?.textContent ?? '').trim());
}

/** The column header as `<th>` — `aria-sort` is read from it. */
function header(table: HTMLElement, name: RegExp): HTMLElement {
  const cell = within(table).getByRole('button', { name }).closest('th');

  expect(cell, `колонки ${String(name)} немає в шапці`).not.toBeNull();

  return cell as HTMLElement;
}

/**
 * The version link in the row with the given template code.
 *
 * ✎ 2026-09-21 (`UI-09`): the row now has TWO links — the template code now leads
 * to its card (`/admin/templates/{id}`), and `getByRole('link')` without refinement
 * would fail with «found two». Selecting by `/versions/` in `href` is not
 * a weakening: the claim below still matches the EXACT `href` of the version, i.e.
 * it catches exactly the mutation it was written for (the row takes a neighbour's versions).
 */
function versionLinkOf(table: HTMLElement, code: string): HTMLAnchorElement {
  const row = within(table)
    .getAllByRole('row')
    .slice(1)
    .find((candidate) => (candidate.querySelector('td')?.textContent ?? '').trim() === code);

  expect(row, `рядка «${code}» немає в таблиці`).toBeDefined();

  const link = within(row as HTMLElement)
    .getAllByRole('link')
    .find((candidate) => (candidate.getAttribute('href') ?? '').includes('/versions/'));

  expect(link, `у рядку «${code}» немає посилання на версію`).toBeDefined();

  return link as HTMLAnchorElement;
}

/** The link to the template CARD in the row with the given code (`UI-09`). */
function cardLinkOf(table: HTMLElement, code: string): HTMLAnchorElement {
  const link = within(table).getByRole('link', { name: code });

  return link as HTMLAnchorElement;
}

const CodeHeader = /templates\.card⟧/;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('TemplatesPage на DataTable: шапка сортує — того сира таблиця не вміла', () => {
  it('колонка коду оголошує стан сортування через `aria-sort`', async () => {
    show({ kind: 'list' });

    const table = await screen.findByRole('table');
    await within(table).findByText('BRAVO');

    /*
     * ⛔ Mutation proof: `sortable: false` on the `code` column — and the `<th>`
     * is left with no `aria-sort` at all (`HeaderCell` sets the attribute only on
     * a sortable column), and there is no button in the header, so `getByRole('button')`
     * inside `header()` finds nothing.
     */
    expect(header(table, CodeHeader).getAttribute('aria-sort')).toBe('none');

    // The order on opening is exactly what the server returned: the suite does not
    // reorder anything until the header is clicked.
    expect(codes(table)).toEqual(['BRAVO', 'ALPHA']);
  });

  it('клац по шапці переставляє рядки, другий — розвертає порядок', async () => {
    show({ kind: 'list' });

    const table = await screen.findByRole('table');
    await within(table).findByText('BRAVO');

    fireEvent.click(within(table).getByRole('button', { name: CodeHeader }));

    expect(codes(table)).toEqual(['ALPHA', 'BRAVO']);
    expect(header(table, CodeHeader).getAttribute('aria-sort')).toBe('ascending');

    fireEvent.click(within(table).getByRole('button', { name: CodeHeader }));

    expect(codes(table)).toEqual(['BRAVO', 'ALPHA']);
    expect(header(table, CodeHeader).getAttribute('aria-sort')).toBe('descending');
  });

  it('після перестановки рядок несе ВЛАСНІ версії, а не версії сусіда', async () => {
    show({ kind: 'list' });

    const table = await screen.findByRole('table');

    /*
     * ⚠ We wait for the template CODE, not for the version number: waiting for the number
     * would make the most interesting mutation («all rows take the versions of the first request»)
     * a failure of the wait, not a failure of the CLAIM about `href` below.
     */
    await within(table).findByText('BRAVO');

    // ⚠ Four, not two (`UI-09`): two links per row — the template card
    // and its version. The number is deliberately kept exact: «at least two» would not
    // notice a vanished versions column.
    await waitFor(() => {
      expect(within(table).getAllByRole('link')).toHaveLength(4);
    });

    fireEvent.click(within(table).getByRole('button', { name: CodeHeader }));

    /*
     * ⛔ Mutation proof: bring back the version lookup by the row POSITION
     * (`versionQueries[index]` in the column `render` instead of `versionsOf.get(
     * template.id)`) — and after sorting `ALPHA` (id 3) will show the link
     * `/admin/templates/3/versions/70`, i.e. the version identifier of the neighbouring
     * template. The href stays plausible, and without this check the defect is visible
     * only by following the link.
     */
    expect(versionLinkOf(table, 'ALPHA').getAttribute('href')).toBe(
      '/admin/templates/3/versions/30',
    );
    expect(versionLinkOf(table, 'BRAVO').getAttribute('href')).toBe(
      '/admin/templates/7/versions/70',
    );
  });

  it('код шаблону веде на ЙОГО картку, а не на картку сусіда (UI-09)', async () => {
    show({ kind: 'list' });

    const table = await screen.findByRole('table');
    await within(table).findByText('BRAVO');

    fireEvent.click(within(table).getByRole('button', { name: CodeHeader }));

    /*
     * ⛔ The same mutation as for versions, only on another column: the card address
     * is built from the ROW's `template.id`. Substituting the row position
     * (`items[index].id`) after sorting would give `ALPHA` the address `…/7` —
     * plausible and someone else's.
     */
    expect(cardLinkOf(table, 'ALPHA').getAttribute('href')).toBe('/admin/templates/3');
    expect(cardLinkOf(table, 'BRAVO').getAttribute('href')).toBe('/admin/templates/7');
  });
});

describe('TemplatesPage на DataTable: порожньо й відмова лишилися різними станами', () => {
  it('порожній перелік пояснює, що саме порожнє', async () => {
    show({ kind: 'empty' });

    expect(await screen.findByText(/templates\.empty⟧/)).toBeDefined();

    // ⛔ Empty means the absence of a table, not a table with only a header.
    expect(screen.queryByRole('table')).toBeNull();
  });

  it('відмова сервера показується відмовою, а не «шаблонів немає»', async () => {
    show({ kind: 'fail' });

    /*
     * ⛔ The main reason this check is here: the move REMOVED the outer
     * `AsyncBoundary`, and the rule «failure ≠ empty» is now held by the wrapper
     * INSIDE the table. Remove the `error` prop in `DataTable` — and in place
     * of the failure «⟦templates.empty⟧» will appear, i.e. the screen will say there are no
     * templates, although they just could not be read.
     */
    const alert = await screen.findByRole('alert');

    expect(within(alert).getByText('Template catalogue is unavailable')).toBeDefined();
    expect(screen.queryByText(/templates\.empty⟧/)).toBeNull();
  });
});

describe('TemplatesPage: версії — ОДИН запит на перелік, не по одному на шаблон (BR-07)', () => {
  /**
   * N+1 mutation proof: two fixture templates (`BRAVO`, `ALPHA`) — and exactly
   * ONE call to `/api/v1/templates/versions`, not two.
   *
   * ⛔ Before this, the list's `useQueries` fired one versions request per EVERY
   * template: two templates — two calls of `/api/v1/templates/{id}/versions`.
   * Bring that code back (replace the batch `useQuery` back with `useQueries` with
   * a `queryFn` by `template.id`) — and the check below would count TWO calls of
   * `/api/v1/templates/versions` instead of one (in fact none —
   * the route would be different, `{id}/versions`), i.e. it would fail.
   */
  it('перелік із двох шаблонів дає рівно один запит версій', async () => {
    show({ kind: 'list' });

    const table = await screen.findByRole('table');
    await within(table).findByText('BRAVO');

    // ⚠ Both rows must reach the screen with their OWN versions — otherwise
    // «one request» would be a cheap (and false) victory: there is one request because
    // there is no data.
    await within(table).findByText('1.0');
    await within(table).findByText('9.9');

    const versionCalls = vi
      .mocked(globalThis.fetch)
      .mock.calls.filter(([input]) => /\/api\/v1\/templates\/versions(\?|$)/.test(String(input)));

    expect(versionCalls).toHaveLength(1);

    // ⚠ Mirror of the main claim: both identifiers are IN ONE
    // request, not «one request that asks only for the first template».
    const requestedUrl = String(versionCalls[0]?.[0] ?? '');
    expect(requestedUrl).toContain('ids=7');
    expect(requestedUrl).toContain('ids=3');
  });
});
