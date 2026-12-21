import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TemplatesPage } from '@/pages/admin/TemplatesPage';

/**
 * The template version status was shown as the SERVER CODE.
 *
 * ⛔ The list printed `{version.version} · {version.status} ·
 * r{version.presentationRevision}` — i.e. `Published` and `Deprecated`
 * reached the screen as English words from `Ecr.Domain/Enums`. This is the same
 * defect that was already removed from `SourcesPage`, `JobsPage`, `HealthPage`,
 * `PeriodsPage` and `DocumentsPage`: a server code is not interface text and is not
 * translated, and the product holds three languages (`D-95`).
 *
 * ⚠ The worse consequence was not about language. An obsolete version (`Deprecated`) did not
 * differ from the current one in anything except the badge's `variant`, which nobody
 * explains — and precisely in the list from which one goes to a version in order to
 * use it.
 *
 * ⛔ This page had NOT A SINGLE test — which is why the defect lived so long.
 */

const templates = {
  items: [{ id: 7, code: 'AIR', versionCount: 2, documentCount: 0, isArchived: false }],
  nextCursor: null,
  totalCount: 1,
};

// ⚠ BR-07: versions now arrive in ONE batch request
// (`GET /api/v1/templates/versions?ids=...`), the response is an array GROUPED
// by template (`TemplateVersionsForTemplate`), not a bare page of one
// template.
const versionsBatch = [
  {
    templateId: 7,
    versions: [
      { id: 1, version: '1.0', status: 'Deprecated', presentationRevision: 2 },
      { id: 2, version: '2.0', status: 'Published', presentationRevision: 1 },
    ],
  },
];

function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: [],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      // ⚠ The order matters: the batch versions address contains `/api/v1/templates`
      // as a prefix, so the narrower branch is checked FIRST. The reverse order
      // would return the list of templates in response to a versions request — and the test would fail
      // for a reason other than the one it checks.
      if (/\/api\/v1\/templates\/versions(\?|$)/.test(url)) {
        return new Response(JSON.stringify(versionsBatch), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/templates')) {
        return new Response(JSON.stringify(templates), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <TemplatesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('TemplatesPage: статус версії — з набору, не кодом сервера', () => {
  it('стан шаблону — позначка набору з розпізнаним станом (UI-34: одна на рядок, від поточної версії)', async () => {
    respond();
    show();

    await screen.findByText('AIR');

    // ⚠ BR-07: versions now arrive in a SEPARATE batch request
    // (`/api/v1/templates/versions`), which starts only AFTER the list
    // templates, we wait specifically for the version marker, not just for the code
    // of the template, otherwise the assertion below could catch the intermediate state
    // "versions not loaded yet".
    await screen.findByText('2.0');

    /*
     * ⛔ Main assertion. `data-status-state` is set by `StatusBadge`, so the
     * state went through the set's table (`statusTable.version`) and was not
     * printed as a string. The mutation "return `{version.status}` into the text"
     * leaves this query empty.
     */
    const marked = [...document.querySelectorAll('[data-status-state]')].map((node) =>
      node.getAttribute('data-status-state'),
    );

    expect(marked).toEqual(['Published']);
  });

  it('код сервера НЕ потрапляє на екран як видимий текст', async () => {
    respond();
    show();

    await screen.findByText('AIR');
    await screen.findByText('2.0');

    /*
     * ⚠ The label comes from the catalog by key `status.version.<state>`, and without a
     * loaded catalog `t()` honestly returns the marked key
     * `⟦status.version.Deprecated⟧`. So the bare word `Deprecated` cannot
     * be on screen, and that is exactly what is checked here.
     *
     * ⛔ Mutation proof: return `{version.status}` into the chip text, and
     * `queryAllByText('Deprecated')` finds exactly one node instead of zero.
     */
    expect(screen.queryAllByText('Deprecated')).toHaveLength(0);
    expect(screen.queryAllByText('Published')).toHaveLength(0);

    // Mirror: the label is still there, it just comes from the catalog.
    expect(document.body.textContent ?? '').toContain('status.version.Published');
  });

  it('перехід на версію оголошується ПОСИЛАННЯМ, а не позначкою', async () => {
    /*
     * ⚠ It used to be `Badge component={Link}` - visually clickable, nothing
     * for a screen reader. Only someone looking at the screen sees the pointer cursor.
     */
    respond();
    show();

    const link = await screen.findByRole('link', { name: /2\.0/ });

    expect(link.getAttribute('href')).toBe('/admin/templates/7/versions/2');
  });
});
