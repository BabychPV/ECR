import type { ReactElement } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { canRestartJob, ForeignJobPermission, isOwnJobOf, JobResultLink, JobRetry } from '@/features/jobs/JobFacts';

/**
 * "Retry" and the link to the result — unit level (`UX-09`, directive
 * №11, T10 #40).
 *
 * ⛔ `canRestartJob` is checked SEPARATELY from the tree: it carries the decision
 * "someone else's task without ViewHealth" and "non-Failed state", and a pure function catches a
 * mutation in this condition more cheaply and precisely than a render with a mocked network.
 *
 * ⚠ `JobRetry` calls `useRestartJob` (i.e. `useMutation`) UNCONDITIONALLY, before
 * its own visibility check — so even the "no button" test needs
 * `QueryClientProvider`.
 */

function show(ui: ReactElement): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>{ui}</QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('canRestartJob — правило показу (чиста функція)', () => {
  it('Failed + власна задача — так', () => {
    expect(canRestartJob('Failed', true, false)).toBe(true);
  });

  it('Failed + System.RunJob без власності — так (S-2)', () => {
    expect(canRestartJob('Failed', false, true)).toBe(true);
  });

  it('мутація: Failed, чужа задача, без System.RunJob — ні', () => {
    expect(canRestartJob('Failed', false, false)).toBe(false);
  });

  it('мутація: не-Failed стан, навіть власна задача з System.RunJob — ні', () => {
    expect(canRestartJob('Running', true, true)).toBe(false);
    expect(canRestartJob('Succeeded', true, true)).toBe(false);
    expect(canRestartJob('Queued', true, true)).toBe(false);
  });
});

describe('isOwnJobOf — власність задачі (S-2)', () => {
  it('право на чужу задачу — System.RunJob, як на сервері', () => {
    expect(ForeignJobPermission).toBe('System.RunJob');
  });

  it('автор збігається з користувачем сеансу — власна', () => {
    expect(isOwnJobOf(7, 7)).toBe(true);
  });

  it('мутація: інший автор, системна задача чи невідомий користувач — не власна', () => {
    expect(isOwnJobOf(8, 7)).toBe(false);
    expect(isOwnJobOf(null, 7)).toBe(false);
    expect(isOwnJobOf(undefined, 7)).toBe(false);
    // ⛔ `undefined === undefined` must not make a system task "own" while the profile is in flight.
    expect(isOwnJobOf(undefined, undefined)).toBe(false);
    expect(isOwnJobOf(7, undefined)).toBe(false);
  });
});

describe('JobRetry — кнопка «Повторити»', () => {
  it('провалена власна задача — кнопка є', () => {
    show(
      <JobRetry jobId="j-1" state="Failed" isOwnJob hasRunJob={false} />,
    );

    expect(screen.getByRole('button', { name: '⟦jobs.restart⟧' })).toBeTruthy();
  });

  it('провалена чужа задача з System.RunJob — кнопка є', () => {
    show(
      <JobRetry jobId="j-2" state="Failed" isOwnJob={false} hasRunJob />,
    );

    expect(screen.getByRole('button', { name: '⟦jobs.restart⟧' })).toBeTruthy();
  });

  it('мутація: провалена чужа задача БЕЗ System.RunJob — кнопки немає', () => {
    show(
      <JobRetry jobId="j-3" state="Failed" isOwnJob={false} hasRunJob={false} />,
    );

    expect(screen.queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();
    expect(document.querySelector('[data-job-retry]')).toBeNull();
  });

  it('мутація: власна задача, не Failed (дзеркало) — кнопки немає', () => {
    show(
      <JobRetry jobId="j-4" state="Running" isOwnJob hasRunJob={false} />,
    );

    expect(screen.queryByRole('button', { name: '⟦jobs.restart⟧' })).toBeNull();
  });
});

describe('JobResultLink — посилання на файл результату', () => {
  it('resultUrl не null — посилання веде саме на нього', () => {
    show(<JobResultLink resultUrl="/api/v1/documents/7/export/e-1" />);

    const link = screen.getByRole('link', { name: '⟦jobs.resultDownload⟧' });
    expect(link.getAttribute('href')).toBe('/api/v1/documents/7/export/e-1');
  });

  it('мутація: resultUrl = null — посилання ігнорується', () => {
    show(<JobResultLink resultUrl={null} />);
    expect(document.querySelector('[data-job-result]')).toBeNull();
  });

  it('resultUrl не задано (undefined) — те саме, що null', () => {
    show(<JobResultLink resultUrl={undefined} />);
    expect(document.querySelector('[data-job-result]')).toBeNull();
  });
});
