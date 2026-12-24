import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ProjectRecalculationFailure } from '@/features/projects/ProjectRecalculationFailure';
import { formatDateTime } from '@/shared/format';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';

/** integ-recalc-self-heal: the project page says which documents a failed job left without a recalculation. */

const Catalog = {
  'projects.recalcFailed.title': 'Not queued: {count}',
  'projects.recalcFailed.what': 'Last attempt {at}: {reason}.',
  'projects.recalcFailed.next': 'Recalculate the project.',
  'projects.recalcUnknown.title': 'Not known',
  'projects.recalcUnknown.what': 'Could not be read, documents may wait.',
  'projects.recalcUnknown.next': 'Try again.',
  'common.retry': 'Retry',
  'nav.jobs': 'Jobs',
  'projects.tab.periods': 'Periods',
  'workflow.recalcFailed': 'the recalculation failed',
  'err.ECR-CALC-0409': 'the queue did not answer',
};

const FailedAt = '2026-12-14T08:00:00Z';

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

type Answer = 'ok' | 'refused' | 'never';

/** Serves the calendar of project 7 with the given failure; `answers` - one per read, the last one repeats. Returns the addresses asked. */
function serve(recalculationFailure: unknown, answers: readonly Answer[] = ['ok'], permissions: readonly string[] = []): string[] {
  const asked: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (url.endsWith('/api/v1/me')) return json({ permissions, grants: {}, denies: [], userId: 1, userName: 'me' });
      const answer = answers[Math.min(asked.length, answers.length - 1)];
      asked.push(url);
      if (answer === 'never') return new Promise<Response>(() => undefined);
      return answer === 'refused'
        ? json({ status: 500, errorCode: 'ECR-SYS-0500', title: 'refused' }, 500)
        : json({ projectId: 7, periodKind: 'Monthly', timeZoneId: 'UTC', periods: [], recalculationFailure });
    }),
  );
  return asked;
}

async function show(): Promise<QueryClient> {
  await loadCatalog('en', 'private');
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <ProjectRecalculationFailure projectId={7} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  return client;
}

const message = (): Element | null => document.querySelector('[data-project-recalculation-failed]');

const unknown = (): Element | null => document.querySelector('[data-project-recalculation-unknown]');

const settled = (client: QueryClient, status: 'success' | 'error'): Promise<void> =>
  waitFor(() => {
    expect(client.getQueryState(['periods', 7, 'recalculationFailure'])?.status).toBe(status);
  });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ProjectRecalculationFailure', () => {
  it('says how many documents, when, why and what to do next, with the way there', async () => {
    const asked = serve({ failedAt: FailedAt, documents: 3, errorCode: 'ECR-CALC-0409' });
    await show();

    await waitFor(() => {
      expect(message()).not.toBeNull();
    });
    const text = message()?.textContent ?? '';
    expect(text).toContain('Not queued: 3');
    expect(text).toContain(`Last attempt ${formatDateTime(FailedAt)}: the queue did not answer.`);
    expect(text).toContain('Recalculate the project.');
    expect(message()?.querySelector('a')?.getAttribute('href')).toBe('/projects/7/periods');

    // The one reader that asks for the failure: the calendar without the flag does not carry it.
    expect(asked).toHaveLength(1);
    expect(asked[0]).toContain('/api/v1/projects/7/periods?withRecalculationFailure=true');
  });

  it.each([['ECR-CALC-0404'], [null]])('error code %s without a text: a general reason, never the raw code', async (errorCode) => {
    serve({ failedAt: FailedAt, documents: 1, errorCode });
    await show();

    await waitFor(() => {
      expect(message()?.textContent).toContain('the recalculation failed');
    });
    expect(message()?.textContent).not.toContain('ECR-CALC-0404');
  });

  it.each([[null], [undefined]])('no failure (%s): no message', async (failure) => {
    serve(failure);
    const client = await show();

    await settled(client, 'success');
    expect(message()).toBeNull();
    expect(unknown()).toBeNull();
  });

  it('the first read is still going: nothing is said yet', async () => {
    const asked = serve(null, ['never']);
    const client = await show();

    await waitFor(() => {
      expect(asked).toHaveLength(1);
    });
    expect(client.getQueryState(['periods', 7, 'recalculationFailure'])?.status).toBe('pending');
    expect(message()).toBeNull();
    expect(unknown()).toBeNull();
  });

  it('the answer cannot be read: says so, without the raw code, and a retry that succeeds takes the message away', async () => {
    const asked = serve(null, ['refused', 'ok']);
    const client = await show();

    await settled(client, 'error');
    await waitFor(() => {
      expect(unknown()).not.toBeNull();
    });
    expect(message()).toBeNull();
    expect(unknown()?.textContent).toContain('Not known');
    expect(unknown()?.textContent).toContain('Could not be read, documents may wait.');
    expect(unknown()?.textContent).toContain('Try again.');
    expect(unknown()?.textContent).not.toContain('ECR-SYS-0500');

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));
    await settled(client, 'success');
    await waitFor(() => {
      expect(unknown()).toBeNull();
    });
    expect(asked).toHaveLength(2);
  });

  it.each([
    [['System.ViewHealth'], '/admin/jobs'],
    [[], undefined],
  ])('the link to the jobs is only for a reader who can open them (%j)', async (permissions, href) => {
    serve(null, ['refused'], permissions);
    const client = await show();

    await settled(client, 'error');
    await waitFor(() => {
      expect(client.getQueryState(['me'])?.status).toBe('success');
      expect(unknown()).not.toBeNull();
      expect(unknown()?.querySelector('a')?.getAttribute('href')).toBe(href);
    });
  });
});
