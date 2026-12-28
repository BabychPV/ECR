import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications, notificationsStore } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { DataSourcePage } from '@/features/integration/DataSourcePage';
import { DataSourceFormModal } from '@/features/integration/DataSourceFormModal';
import type { DataSource, DataSourceTestResult } from '@/features/integration/dataSourceApi';
import { runSourceTest, SourceTestClientTimeoutSeconds } from '@/features/integration/sourceTest';
import { testTheme } from '@/test/render';

/**
 * source-test-hang (defect-2026-12-09, «Доповнення» + п. 4 виправлення): перевірка з'єднання без вікна з причиною,
 * хід і результат — у штатному сповіщенні `source-test-<code>`, скасування й клієнтський тайм-аут.
 *
 * Кожен тест червоний на старому коді (до цієї зміни); рядок, на якому він падав, названо в коментарі тесту.
 * Старі рядки — `DataSourceDrawer.tsx:216` (`onClick={() => setTesting(true)}` відкривав `TestDataSourceModal`),
 * `TestDataSourceModal.tsx:139` (`disabled={trimmed.length === 0}` — без причини запиту немає),
 * `FormTestConnection.tsx:67` (`disabled={disabled || trimmed.length === 0 || test.isPending}`).
 * Сповіщень перевірки на старому коді не було взагалі, а `sourceTest.tsx` не існувало.
 */

const Code = 'PI-AIR';
const NoticeId = `source-test-${Code}`;
const TestPath = '/api/v1/data-sources/7/test';

const Source = {
  id: 7,
  code: Code,
  nameL10n: { en: 'PI Air' },
  transport: 'PiSqlClient',
  endpoint: 'Driver={PI SQL Client};AF Server=pi.example.invalid;AF Database=ECR',
  secondaryEndpoint: null,
  catalog: null,
  maxParallel: 4,
  isActive: true,
  hasSecret: false,
  rowVersion: 'AAAAAAAAB9E=',
  sourceEntities: 0,
  collectionSchedules: 0,
  authMode: 'Windows',
  userName: null,
  hasPassword: false,
  credentialsState: 'Ok',
  credentialsRejectedAt: null,
} as unknown as DataSource;

interface Sent {
  readonly path: string;
  readonly body: unknown;
  readonly signal: AbortSignal | null;
}

/** Відповіді на POST перевірки тримає тест: `reply(...)` відпускає найдавніший запит. */
function serveHeld(): { sent: Sent[]; reply: (body: unknown, status?: number) => void } {
  const sent: Sent[] = [];
  const pending: ((response: Response) => void)[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      const method = String(init?.method ?? 'GET').toUpperCase();

      // Профіль з Integration.Manage: сторінка з'єднання бере права з сесії (ux-sources-panel), а не з пропсів.
      if (method === 'GET' && path.endsWith('/api/v1/me')) {
        return Promise.resolve(
          json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Integration.Manage'], simulatedForUserId: null, userId: 1, userName: 'tester' }),
        );
      }
      if (method === 'GET') return Promise.resolve(json([]));

      sent.push({ path, body: init?.body === undefined ? null : JSON.parse(String(init.body)), signal: init?.signal ?? null });

      return new Promise<Response>((resolve, reject) => {
        pending.push(resolve);
        init?.signal?.addEventListener('abort', () => reject(init.signal?.reason));
      });
    }),
  );

  return {
    sent,
    reply: (body, status = 200) => {
      pending.shift()?.(json(body, status));
    },
  };
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

/** Корінь сповіщень — ОКРЕМИМ рендером, як `<Notifications/>` застосунку: шухляду можна зняти, а його ні. */
function renderNotifications(): void {
  render(
    <MantineProvider theme={testTheme}>
      <Notifications />
    </MantineProvider>,
  );
}

function renderDrawer(): { unmount: () => void } {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[`/admin/sources?panel=${Code}`]}>
          <DataSourcePage
            source={Source}
            reads={{ data: [], error: null, isPending: false, dataUpdatedAt: 0, refetch: () => undefined }}
            context={{ connectionNames: new Map(), schedules: new Map() }}
            mayCollect={false}
            collectingId={null}
            onCollect={() => undefined}
            onOpenItem={() => undefined}
            onDeleted={() => undefined}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function testButton(): HTMLButtonElement {
  return document.querySelector<HTMLButtonElement>('[data-test-connection]') as HTMLButtonElement;
}

function notice(): { loading?: boolean; color?: string; autoClose?: number | boolean } | undefined {
  return notificationsStore.getState().notifications.find((item) => item.id === NoticeId);
}

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
  act(() => notifications.clean());
});

describe('source-test-hang: перевірка з картки — без вікна, статус у сповіщенні', () => {
  it('без вікна з причиною: натиск одразу шле ОДИН запит із порожнім тілом і показує сповіщення ходу', async () => {
    const server = serveHeld();
    renderNotifications();
    renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    fireEvent.click(testButton());

    // Старий код: DataSourceDrawer.tsx:216 відкривав діалог із полем причини — тут з'являвся textbox, а запиту не було.
    expect(screen.queryByRole('textbox')).toBeNull();
    await waitFor(() => expect(server.sent).toHaveLength(1));
    expect(server.sent[0]?.path).toBe(TestPath);
    expect(server.sent[0]?.body).toEqual({});

    expect(notice()?.loading).toBe(true);
    expect(await screen.findByText('⟦sources.testWaiting⟧')).toBeTruthy();
    expect(screen.getByText('⟦sources.testTitle (name=PI Air)⟧')).toBeTruthy();

    server.reply({ ok: true, entities: 3, error: null });
    await waitFor(() => expect(notice()?.loading).toBe(false));
  });

  it('повторний натиск, поки перевірка йде, другого запиту не шле', async () => {
    const server = serveHeld();
    renderNotifications();
    renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    fireEvent.click(testButton());
    await waitFor(() => expect(server.sent).toHaveLength(1));
    // Кнопка вимкнена лише для ЦЬОГО з'єднання; навіть прямий виклик повз неї запиту не шле.
    expect(testButton().disabled).toBe(true);
    fireEvent.click(testButton());
    const request = vi.fn(() => new Promise<DataSourceTestResult>(() => undefined));
    await runSourceTest({ code: Code, name: 'PI Air', request });

    // Старий код: DataSourceDrawer.tsx:216 — перший натиск лише відкривав діалог, `sent` лишався порожнім.
    expect(server.sent).toHaveLength(1);
    expect(request).not.toHaveBeenCalled();

    server.reply({ ok: true, entities: 3, error: null });
    await waitFor(() => expect(testButton().disabled).toBe(false));
  });

  it('хід → успіх: те саме сповіщення стає зеленим, з кількістю сутностей і автозакриттям', async () => {
    const server = serveHeld();
    renderNotifications();
    renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    fireEvent.click(testButton());
    // Старий код: сповіщення `source-test-<code>` не було — результат малював банер у діалозі (TestDataSourceModal.tsx:131).
    await waitFor(() => expect(notice()?.loading).toBe(true));

    server.reply({ ok: true, entities: 20000, error: null });

    expect(await screen.findByText('⟦sources.testOk⟧')).toBeTruthy();
    expect(notice()).toMatchObject({ loading: false, color: 'statusSuccess', autoClose: 6000 });
    expect(screen.getByText(/sources\.testEntities/)).toBeTruthy();
    expect(screen.queryByText('⟦sources.testWaiting⟧')).toBeNull();
  });

  it('хід → відмова джерела: червоне сповіщення з причиною з каталогу, без автозакриття', async () => {
    const server = serveHeld();
    renderNotifications();
    renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    fireEvent.click(testButton());
    await waitFor(() => expect(notice()?.loading).toBe(true));
    server.reply({ ok: false, entities: 0, error: 'unreachable', messageKey: 'integration.test.failed.unreachable' });

    // Старий код: TestDataSourceModal.tsx:139 — без причини запиту не було, тож і відмови не було.
    expect(await screen.findByText('⟦sources.testFailed⟧')).toBeTruthy();
    expect(screen.getByText(/integration\.test\.failed\.unreachable/)).toBeTruthy();
    expect(notice()).toMatchObject({ loading: false, color: 'statusError', autoClose: false });
  });

  it('серверний дедлайн: текст тайм-ауту з секундами з відповіді', async () => {
    const server = serveHeld();
    renderNotifications();
    renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    fireEvent.click(testButton());
    await waitFor(() => expect(notice()?.loading).toBe(true));
    server.reply({ ok: false, entities: 0, error: 'timeout', messageKey: 'integration.test.timeout', timeoutSeconds: 90 });

    // Старий код: outcomeOf (TestDataSourceModal.tsx:45) підставляв лише `{dataSource}` — `{seconds}` лишався порожнім.
    expect(await screen.findByText('⟦integration.test.timeout (seconds=90)⟧')).toBeTruthy();
    expect(notice()).toMatchObject({ color: 'statusError', autoClose: false });
  });

  it('«Отменить» у сповіщенні перериває запит (signal.aborted) і повертає кнопку', async () => {
    const server = serveHeld();
    renderNotifications();
    renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    fireEvent.click(testButton());
    await waitFor(() => expect(server.sent).toHaveLength(1));

    // Старий код: «Отмена» лише закривала діалог (TestDataSourceModal.tsx:131), `signal` у запит не передавався.
    fireEvent.click(await screen.findByRole('button', { name: '⟦sources.testStop⟧' }));

    expect(server.sent[0]?.signal?.aborted).toBe(true);
    expect(await screen.findByText('⟦sources.testAborted⟧')).toBeTruthy();
    expect(notice()).toMatchObject({ loading: false, color: 'statusWarning' });
    await waitFor(() => expect(testButton().disabled).toBe(false));
  });

  it(`клієнтський тайм-аут: через ${String(SourceTestClientTimeoutSeconds)} с запит перервано, текст тайм-ауту`, async () => {
    const server = serveHeld();
    renderNotifications();
    renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    vi.useFakeTimers();
    fireEvent.click(testButton());
    await act(async () => {
      await Promise.resolve();
    });
    expect(server.sent).toHaveLength(1);

    act(() => {
      vi.advanceTimersByTime(SourceTestClientTimeoutSeconds * 1000 - 1);
    });
    expect(notice()?.loading).toBe(true);
    expect(server.sent[0]?.signal?.aborted).toBe(false);

    act(() => {
      vi.advanceTimersByTime(1);
    });

    // Старий код: тайм-ауту запиту не було (п. 4 дефекту) — спінер висів, доки сервер не відповість.
    expect(server.sent[0]?.signal?.aborted).toBe(true);
    expect(notice()).toMatchObject({ loading: false, color: 'statusError', autoClose: false });
    expect(screen.getByText('⟦integration.test.timeout (seconds=105)⟧')).toBeTruthy();
    expect(testButton().disabled).toBe(false);
  });

  it('шухляду закрито під час перевірки — результат однаково показано', async () => {
    const server = serveHeld();
    renderNotifications();
    const drawer = renderDrawer();
    await waitFor(() => expect(testButton()).not.toBeNull());

    fireEvent.click(testButton());
    await waitFor(() => expect(server.sent).toHaveLength(1));
    drawer.unmount();

    server.reply({ ok: true, entities: 3, error: null });

    // Старий код: результат жив у діалозі всередині шухляди (DataSourceDrawer.tsx:290) — знятий разом із нею.
    expect(await screen.findByText('⟦sources.testOk⟧')).toBeTruthy();
    expect(notice()).toMatchObject({ color: 'statusSuccess' });
  });
});

describe('source-test-hang: перевірка з форми — без поля причини', () => {
  it('у формі немає поля причини; натиск одразу шле один запит, результат — у сповіщенні', async () => {
    const server = serveHeld();
    renderNotifications();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <MemoryRouter>
            <DataSourceFormModal opened source={Source} onClose={() => undefined} />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    const button = await screen.findByRole('button', { name: '⟦sources.testConnection⟧' });
    expect(screen.queryByText(/sources\.testReason/)).toBeNull();

    // Старий код: FormTestConnection.tsx:67 — кнопка вимкнена, доки причини немає; запиту не було.
    fireEvent.click(button);
    await waitFor(() => expect(server.sent).toHaveLength(1));
    expect(server.sent[0]?.path).toBe('/api/v1/data-sources/test-connection');
    expect(server.sent[0]?.body).not.toHaveProperty('reason');

    server.reply({ ok: true, entities: 5, error: null });
    expect(await screen.findByText('⟦sources.testOk⟧')).toBeTruthy();
  });
});
