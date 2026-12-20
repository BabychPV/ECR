import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { TemplateVersionPage } from '@/pages/admin/TemplateVersionPage';

/**
 * Directive D15 §0, rule L10 - the same class as #444/#446/#449/#451/#452,
 * #454/#455/#456/#457.
 *
 * ⛔ The version state is computed as `versionsList.data?.items.find(…)?.status`, so
 * when `GET /templates/{id}/versions` fails it is `undefined` - exactly the same
 * value as "the version is not in the list". Both buttons
 * (`canPublish`/`canWithdraw`) therefore DISAPPEARED without a word, and
 * an administrator with the `Template.Publish` permission read the screen as "the version is already
 * published" or "no permission".
 *
 * ⚠ The buttons stay hidden - when the state is unknown, the action must degrade toward
 * DENIAL (the same conclusion as in `PeriodsPage`, #452). The subject of this
 * check is that instead of silence the CAUSE is now visible, and that the banner is seen only by
 * someone who can publish at all.
 */

const SeededStrings: Record<string, string> = {
  'version.title': 'Template version',
  'version.publish': 'Publish',
  'version.deprecate': 'Withdraw from use',
  'version.clone': 'Clone version',
  'version.relations': 'Table relations',
  'periodRules.title': 'Period access rules',
  'common.retry': 'Retry',
};

/** ⚠ Without `messageKey` the detail does not reach the screen (language decision). */
const Refusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'перелік версій шаблону прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-versions-1',
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json',
    },
  });
}

function stubFetch(options: { versionsFail: boolean; mayPublish: boolean }): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: SeededStrings });
      }

      if (url.includes('/me')) {
        return json({
          userId: 0,
          userName: 'test',
          language: 'en',
          permissions: options.mayPublish
            ? ['Template.Publish', 'Template.Edit', 'Template.View']
            : ['Template.Edit', 'Template.View'],
          isSimulation: false,
        });
      }

      if (url.includes('/structure')) {
        return json({
          isEditable: true,
          presentationRevision: 0,
          sheets: [],
          templateVersionId: 1,
        });
      }

      if (url.includes('/versions?limit=')) {
        return options.versionsFail
          ? json(Refusal, 500)
          : json({
              items: [
                {
                  id: 1,
                  version: '1.0.0.0',
                  status: 'Draft',
                  presentationRevision: 0,
                  clonedFromVersionId: null,
                  publishedAt: null,
                },
              ],
              nextCursor: null,
              totalCount: null,
            });
      }

      return json([]);
    }),
  );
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

async function renderPage(options: { versionsFail: boolean; mayPublish: boolean }): Promise<void> {
  stubFetch(options);
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/templates/1/versions/1']}>
          <Routes>
            <Route
              path="/admin/templates/:id/versions/:versionId"
              element={<TemplateVersionPage />}
            />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('TemplateVersionPage: відмова переліку версій ≠ «публікувати не можна»', () => {
  it('перелік версій не приїхав — причина з кодом на екрані, а не зниклі кнопки без слів', async () => {
    await renderPage({ versionsFail: true, mayPublish: true });

    // ⚠ Ceiling 30 s, not 400: the banner is either there right after the failure or not there
    // at all, and the mutation must go red quickly.
    const alert = await waitFor(() => screen.getByRole('alert'), { timeout: 30_000 });

    expect(alert.textContent ?? '').toContain('перелік версій шаблону прочитати не вдалося');
    expect(alert.textContent ?? '').toContain('ECR-SYS-0500');

    /*
     * ⚠ After the failure arrives - and only after it - we assert about the buttons:
     * the unknown state still blocks the action (degradation toward denial), it is just
     * that now this is said out loud.
     */
    expect(screen.queryByText('Publish')).toBeNull();
    expect(screen.queryByText('Withdraw from use')).toBeNull();
  });

  it('перелік приїхав — кнопка публікації на місці, банера немає', async () => {
    await renderPage({ versionsFail: false, mayPublish: true });

    // ⚠ Mirror: without it "fixing" could be done with a banner shown always.
    expect(await screen.findByText('Publish')).not.toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('без права публікувати відмова цього переліку банера НЕ дає', async () => {
    await renderPage({ versionsFail: true, mayPublish: false });

    // ⚠ A sign that the session and structure have already arrived: "Clone version" does not depend on
    // the version status, but does depend on the `Template.Edit` permission (b4b: in the "More" menu).
    fireEvent.click(await screen.findByTestId('version-more'));
    await screen.findByText('Clone version');

    expect(screen.queryByRole('alert')).toBeNull();
  });
});
