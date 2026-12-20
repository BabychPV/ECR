import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { createQueryClient } from '@/app/queryClient';
import { testTheme } from '@/test/render';

/**
 * audit-filters-live AC-6: the cell change log that failed by timeout (`503 ECR-SYS-0503`) does not re-request itself.
 * ⛔ The app client (`createQueryClient`, not the test one with `retry: false`): on base 7afb19c97 the request was repeated
 * twice more (2 s, 4 s) - on live that is ~100 s of skeleton and three SQL sessions of ~30 s each. Now - one failure and «Retry».
 */
const SlowEnvTimeout = 60_000;
const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('AuditPage: відмова журналу без самоповтору (AC-6)', () => {
  it(
    '503 тайм-ауту показується одразу з Retry і не повторюється без кліку',
    async () => {
      let cells = 0;
      vi.stubGlobal(
        'fetch',
        vi.fn(async (input: RequestInfo | URL) => {
          const url = new URL(String(input), 'http://x');
          if (url.pathname === '/api/v1/me') {
            return json({ userId: 1, userName: 'a', language: 'en', permissions: ['Security.ViewAudit'] });
          }
          if (url.pathname === '/api/v1/audit/cells') {
            cells += 1;
            return json({ status: 503, title: 'Service unavailable', errorCode: 'ECR-SYS-0503' }, 503);
          }
          return json(null);
        }),
      );

      render(
        <QueryClientProvider client={createQueryClient()}>
          <MantineProvider theme={testTheme}>
            <MemoryRouter initialEntries={['/admin/audit?from=2026-11-18&to=2026-11-25&documentId=96']}>
              <AuditPage />
            </MemoryRouter>
          </MantineProvider>
        </QueryClientProvider>,
      );

      const retry = await screen.findByRole('button', { name: /retry|повторити/i }, { timeout: 3_000 });
      expect(cells).toBe(1);

      // The library retry on the base came after 2 s ±20 %; we wait longer - the request stays single.
      await new Promise((resolve) => setTimeout(resolve, 3_000));
      expect(cells).toBe(1);

      await userEvent.click(retry);
      await vi.waitFor(() => expect(cells).toBe(2));
    },
    SlowEnvTimeout,
  );
});
