import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { testTheme } from '@/test/render';

/**
 * The «Structure» tab as a lazy chunk (`AuditPage`, D-132): «Export» and the structure change log - under ONE boundary
 * `Suspense`.
 *
 * ⛔ The subject is the markup while the log chunk is in flight: the «Export» button (its chunk has already arrived) must not appear alone above
 * an empty place and then be shifted by the log arriving afterwards. Both appear together when the log has arrived.
 *
 * ⚠ The gate is `use(promise)` in the replaced component, NOT `await` in the `vi.mock` factory: the page itself preloads
 * the tab chunks (`preloadAuditTabs`), and a second `import()` of the same module while the async factory is still running, vitest
 * would hand back as the real module (see `VersionDiffButton.lateChunk.test.tsx`).
 *
 * Mutation proof: move `<StructureExportButton>` from under the shared boundary into its own `Suspense` - the test is red
 * («Export» is visible before the log arrives).
 *
 * ⚠ The catalog is not loaded: `t()` gives `⟦key⟧`.
 */
const chunk = vi.hoisted(() => {
  let release: () => void = () => undefined;
  const ready = new Promise<void>((resolve) => {
    release = resolve;
  });

  return { ready, open: () => release(), loaded: false as boolean };
});

vi.mock('@/features/audit/StructureChangesPanel', async (importOriginal) => {
  const { createElement, use } = await import('react');
  const actual = await importOriginal<typeof import('@/features/audit/StructureChangesPanel')>();
  function LatePanel(props: Parameters<typeof actual.StructureChangesPanel>[0]): ReturnType<typeof actual.StructureChangesPanel> {
    use(chunk.ready);

    return createElement(actual.StructureChangesPanel, props);
  }

  chunk.loaded = true;

  return { ...actual, StructureChangesPanel: LatePanel };
});

const Page = {
  items: [
    {
      changedAt: '2026-01-05T10:00:00Z',
      changedByUserId: 41,
      changeReason: null,
      entityId: 3,
      entityType: 'cfg.RegistryDef',
      newJson: null,
      oldJson: null,
      operation: 'SaveRules',
    },
  ],
  nextCursor: null,
  totalCount: null,
};

const SlowEnvTimeout = 60_000;

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('AuditPage: вкладка «Structure» лінивим чанком', () => {
  it(
    '«Export» і журнал з’являються разом, коли приїхав чанк журналу',
    async () => {
      let meAnswered = false;
      vi.stubGlobal(
        'fetch',
        vi.fn(async (input: RequestInfo | URL) => {
          const url = String(input);
          const json = (body: unknown): Response =>
            new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

          if (url.endsWith('/api/v1/me')) {
            meAnswered = true;

            return json({
              userId: 1,
              userName: 'auditor',
              language: 'en',
              permissions: ['Security.ViewAudit'],
              isSimulation: false,
              denies: [],
              grants: {},
              mustChangePassword: false,
              simulatedForUserId: null,
            });
          }

          return json(url.includes('/api/v1/audit/') ? Page : null);
        }),
      );

      render(
        <MantineProvider theme={testTheme}>
          <MemoryRouter initialEntries={['/admin/audit?view=structure&from=2026-01-01&to=2026-01-08']}>
            <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
              <AuditPage />
            </QueryClientProvider>
          </MemoryRouter>
        </MantineProvider>,
      );

      // The session answered (without it «Export» is not drawn at all - the check below would be empty), the factory finished.
      await waitFor(() => expect(meAnswered).toBe(true), { timeout: SlowEnvTimeout });
      await waitFor(() => expect(chunk.loaded).toBe(true), { timeout: SlowEnvTimeout });
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 50));
      });

      // The log chunk is «in flight»: neither the log nor a lone «Export» button.
      expect(screen.queryByText('Save rules')).toBeNull();
      expect(screen.queryByRole('button', { name: '⟦audit.exportCsv⟧' })).toBeNull();

      chunk.open();
      await screen.findByText('Save rules', {}, { timeout: SlowEnvTimeout });
      expect(screen.getByRole('button', { name: '⟦audit.exportCsv⟧' })).toBeTruthy();
    },
    SlowEnvTimeout,
  );
});
