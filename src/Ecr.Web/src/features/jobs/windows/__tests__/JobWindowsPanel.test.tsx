import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { mantineProviderProps } from '@/shared/theme/provider';
import JobWindowsPanel from '../JobWindowsPanel';
import { isDeploymentWindowsText, isJobTimeText, type JobWindowsView } from '../jobWindowsApi';

/**
 * ✎ integ-job-windows-screen (AC-3): the "Schedules" tab: the job list comes from the server (the client does not know the codes), time
 * change with preview and reason (`PUT …/job-windows/{code}`), without `System.ManageJobSchedules` there is no change button (✎ review #1307:
 * `System.RunJob` does not change windows itself); deployment windows are data from the server, edited right here (`PUT …/deployment-windows`).
 */
const View: JobWindowsView = {
  serverTimeZone: 'FLE Standard Time',
  deploymentWindows: {
    windows: ['01:00-01:30', '04:00-04:30'],
    value: '01:00-01:30, 04:00-04:30',
    source: 'Configuration',
    configKey: 'Jobs:DeploymentWindows',
    configuredValue: '01:00-01:30, 04:00-04:30',
    modifiedAt: null,
    modifiedBy: null,
    maxCount: 10,
  },
  items: [
    {
      code: 'server-job-a',
      labelKey: 'jobWindows.job.server-job-a',
      kind: 'Window',
      value: '02:15-05:00',
      source: 'System',
      configKey: 'X:NightWindow',
      configuredValue: null,
      defaultValue: '02:15-05:00',
      nextRunUtc: '2026-12-18T00:15:00Z',
      lastRun: { startedAt: '2026-12-17T00:15:00Z', finishedAt: '2026-12-17T00:56:00Z', status: 'Succeeded', durationSeconds: 2460 },
      modifiedAt: '2026-12-17T08:40:00Z',
      modifiedBy: 'Admin',
      deploymentOverlaps: ['01:00-01:30', '04:00-04:30'],
    },
    {
      code: 'server-job-b',
      labelKey: 'jobWindows.job.server-job-b',
      kind: 'DailyAt',
      value: '02:15',
      source: 'Default',
      configKey: 'X:Start',
      configuredValue: null,
      defaultValue: '02:15',
      nextRunUtc: '2026-12-18T00:15:00Z',
      lastRun: null,
      modifiedAt: null,
      modifiedBy: null,
      deploymentOverlaps: ['01:00-01:30'],
    },
  ],
};

interface Call {
  readonly url: string;
  readonly method: string;
  readonly body: unknown;
}

function stubFetch(permissions: string[], calls: Call[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ url, method, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null });
      const json = (body: unknown): Promise<Response> =>
        Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } }));
      if (url.includes('/api/v1/me')) {
        return json({ userId: 1, userName: 'admin', language: 'en', permissions, grants: {}, denies: [], isSimulation: false, simulatedForUserId: null, mustChangePassword: false });
      }
      if (url.includes('/preview')) {
        return json({
          code: 'server-job-b', valid: true, value: '05:10', currentValue: '02:15',
          currentNextRunUtc: '2026-12-18T00:15:00Z', nextRunUtc: '2026-12-18T03:10:00Z', lengthMinutes: 0, deploymentOverlaps: [],
        });
      }
      if (url.endsWith('/api/v1/settings/job-windows/deployment-windows') && method === 'PUT') {
        return json({ ...View.deploymentWindows, windows: ['05:00-05:30'], value: '05:00-05:30', source: 'System' });
      }
      if (url.includes('/api/v1/settings/job-windows/') && method === 'PUT') {
        return json({ code: 'server-job-b', valid: true, value: '05:10', currentValue: '05:10', currentNextRunUtc: '2026-12-18T03:10:00Z', nextRunUtc: '2026-12-18T03:10:00Z', lengthMinutes: 0, deploymentOverlaps: [] });
      }
      if (url.endsWith('/api/v1/settings/job-windows')) return json(View);
      return Promise.resolve(new Response('null', { status: 404 }));
    }),
  );
}

function show(): void {
  render(
    <MantineProvider {...mantineProviderProps}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/jobs?tab=windows']}>
          <JobWindowsPanel />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('вкладка розкладів задач', () => {
  it('показує задачі з сервера: значення, джерело, перетин із викладкою, тривалість', async () => {
    stubFetch(['System.ViewHealth', 'System.ManageJobSchedules'], []);
    show();

    await waitFor(() => expect(document.querySelector('[data-job-window-value="server-job-b"]')).not.toBeNull());
    expect(document.querySelector('[data-job-window-value="server-job-a"]')?.textContent).toBe('02:15-05:00');
    expect(document.querySelector('[data-job-window-source="System"]')).not.toBeNull();
    expect(document.querySelector('[data-job-window-source="Default"]')).not.toBeNull();
    // Deployment windows come from the server, the source is configuration.
    expect(document.querySelector('[data-deployment-windows-value]')?.textContent).toBe('01:00-01:30, 04:00-04:30');
    expect(document.querySelector('[data-deployment-windows-source="Configuration"]')).not.toBeNull();
    expect(screen.getAllByText('⟦jobWindows.overlapBadge⟧')).toHaveLength(2);
    expect(screen.getByText('⟦jobWindows.durationMinutes (minutes=41)⟧')).toBeTruthy();
    expect(screen.getByText('⟦jobWindows.never⟧')).toBeTruthy();
  });

  it('зміна часу — перегляд, обов’язкова причина, PUT із кодом задачі від сервера', async () => {
    const calls: Call[] = [];
    stubFetch(['System.ViewHealth', 'System.ManageJobSchedules'], calls);
    show();

    const change = await waitFor(() => {
      const button = document.querySelector<HTMLButtonElement>('[data-job-window-change="server-job-b"]');
      expect(button).not.toBeNull();
      return button!;
    });
    fireEvent.click(change);

    const input = await waitFor(() => {
      const field = document.querySelector<HTMLInputElement>('[data-job-window-input]');
      expect(field).not.toBeNull();
      return field!;
    });
    fireEvent.change(input, { target: { value: '05:10' } });
    await waitFor(() => expect(document.querySelector('[data-job-window-preview]')).not.toBeNull());

    const save = document.querySelector<HTMLButtonElement>('[data-dialog-primary]')!;
    expect(save.disabled).toBe(true);
    fireEvent.change(document.querySelector<HTMLTextAreaElement>('[data-job-window-reason]')!, { target: { value: ' After deployment ' } });
    await waitFor(() => expect(save.disabled).toBe(false));
    fireEvent.click(save);

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    const put = calls.find((c) => c.method === 'PUT')!;
    expect(put.url).toContain('/api/v1/settings/job-windows/server-job-b');
    expect(put.body).toEqual({ value: '05:10', reason: 'After deployment' });
  });

  it.each([[['System.ViewHealth']], [['System.ViewHealth', 'System.RunJob']]])('з правами %j кнопок зміни немає, є пояснення', async (permissions) => {
    stubFetch(permissions, []);
    show();

    await waitFor(() => expect(document.querySelector('[data-job-windows-readonly]')).not.toBeNull());
    expect(document.querySelector('[data-job-window-change]')).toBeNull();
    expect(document.querySelector('[data-deployment-windows-change]')).toBeNull();
    expect(document.querySelector('[data-deployment-windows-value]')?.textContent).toBe('01:00-01:30, 04:00-04:30');
  });

  it('вікна викладки — зміна з причиною, PUT …/deployment-windows; недійсний перелік не зберігається', async () => {
    const calls: Call[] = [];
    stubFetch(['System.ViewHealth', 'System.ManageJobSchedules'], calls);
    show();

    const change = await waitFor(() => {
      const button = document.querySelector<HTMLButtonElement>('[data-deployment-windows-change]');
      expect(button).not.toBeNull();
      return button!;
    });
    fireEvent.click(change);

    const input = await waitFor(() => {
      const field = document.querySelector<HTMLInputElement>('[data-deployment-windows-input]');
      expect(field).not.toBeNull();
      return field!;
    });
    expect(input.value).toBe('01:00-01:30, 04:00-04:30');
    const save = document.querySelector<HTMLButtonElement>('[data-deployment-windows-dialog] [data-dialog-primary]')!;
    fireEvent.change(document.querySelector<HTMLTextAreaElement>('[data-deployment-windows-reason]')!, { target: { value: ' New slot ' } });
    fireEvent.change(input, { target: { value: '05:00-05:00' } });
    await waitFor(() => expect(save.disabled).toBe(true));
    fireEvent.change(input, { target: { value: '05:00-05:30' } });
    await waitFor(() => expect(save.disabled).toBe(false));
    fireEvent.click(save);

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    const put = calls.find((c) => c.method === 'PUT')!;
    expect(put.url).toContain('/api/v1/settings/job-windows/deployment-windows');
    expect(put.body).toEqual({ value: '05:00-05:30', reason: 'New slot' });
  });

  // ✎ fx-jobwin-dialog-flash AC-1 (tester b86): after "Save" the dialog briefly showed a red "at most 0 windows": the closed dialog
  // (`view = null`) had a limit of 0 and validated the already saved text. While closing, no validation message.
  it.each([
    { typed: '05:00-05:30', note: 'one window' },
    { typed: '02:00-02:20, 05:00-05:30, 23:00-23:40', note: 'three windows' },
  ])('після Save ($note) повідомлення валідації не з\u2019являється ні на мить', async ({ typed }) => {
    const calls: Call[] = [];
    stubFetch(['System.ViewHealth', 'System.ManageJobSchedules'], calls);
    show();

    const change = await waitFor(() => {
      const button = document.querySelector<HTMLButtonElement>('[data-deployment-windows-change]');
      expect(button).not.toBeNull();
      return button!;
    });
    fireEvent.click(change);
    const input = await waitFor(() => {
      const field = document.querySelector<HTMLInputElement>('[data-deployment-windows-input]');
      expect(field).not.toBeNull();
      return field!;
    });
    fireEvent.change(document.querySelector<HTMLTextAreaElement>('[data-deployment-windows-reason]')!, { target: { value: 'New slot' } });
    fireEvent.change(input, { target: { value: typed } });
    const save = document.querySelector<HTMLButtonElement>('[data-deployment-windows-dialog] [data-dialog-primary]')!;
    await waitFor(() => expect(save.disabled).toBe(false));

    const seen: string[] = [];
    const record = (): void => {
      if (document.body.textContent?.includes('jobWindows.deploymentInvalid')) seen.push(document.body.textContent);
    };
    const observer = new MutationObserver(record);
    observer.observe(document.body, { childList: true, subtree: true, characterData: true, attributes: true });
    fireEvent.click(save);

    await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
    await waitFor(() => expect(document.querySelector('[data-deployment-windows-dialog]')).toBeNull());
    record();
    observer.disconnect();

    expect(seen, 'червоне повідомлення валідації з\u2019явилось під час закриття').toHaveLength(0);
  });

  it.each([
    ['', true],
    ['01:00-01:30, 23:00-00:30', true],
    ['01:00-01:30;04:00-04:30', true],
    ['01:00-01:00', false],
    ['01:00', false],
    ['01:00-01:30, x', false],
  ])('вікна викладки «%s» → %s', (text, ok) => {
    expect(isDeploymentWindowsText(text, 10)).toBe(ok);
  });

  it.each([
    ['Window', '02:15-05:00', true],
    ['Window', '22:00-01:00', true],
    ['Window', '02:15-02:15', false],
    ['Window', '02:15', false],
    ['Window', '24:00-01:00', false],
    ['DailyAt', '02:15', true],
    ['DailyAt', '2:15', false],
    ['DailyAt', '02:15-05:00', false],
  ])('формат %s «%s» → %s', (kind, text, ok) => {
    expect(isJobTimeText(kind, text)).toBe(ok);
  });
});
