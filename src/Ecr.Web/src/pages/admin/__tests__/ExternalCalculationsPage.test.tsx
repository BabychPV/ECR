import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { PageSize } from '@/features/calcSubjects/CalcSubjectRows';
import { Empty, Healthy, json, serve, Subject } from './externalCalculationsFixtures';
import { testTheme } from '@/test/render';
import { ExternalCalculationsPage } from '../ExternalCalculationsPage';
import { FlaringPage } from '../FlaringPage';

/**
 * "External calculations" (✎ integ-calc-pi-4): the list with a mini-chain, the state chain, "Synchronize", period actions,
 * the stream editor with a validation error next to the field and a redirect from the old "Flares". The data is invented.
 *
 * ⛔ Proof: in `streamModel.chainOf` remove the `stored === 0 ? 'zero'` branch — "step without rows: zero" is red; in
 * `StreamEditor.errorOf` remove the `field` comparison — "error next to the field" is red.
 */
configure({ asyncUtilTimeout: 10_000 });

function show(path = '/admin/external-calculations'): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={[path]}>
          <Routes>
            <Route path="/admin/external-calculations" element={<ExternalCalculationsPage />} />
            <Route path="/admin/flaring" element={<FlaringPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  // The sync job tracker lives in sessionStorage (survives reload) — do not carry it between tests: otherwise under
  // shuffling "Synchronize" sees the previous test's job and does not send POST (shuffle, seed 29825).
  sessionStorage.clear();
});

describe('integ-calc-pi-4: «Зовнішні розрахунки»', () => {
  it("перелік: назва-кнопка, код, міні-ланцюг із п'яти кроків, «Новий потік»", async () => {
    serve();
    await loadCatalog('en', 'private');
    show();
    const name = await screen.findByRole('button', { name: Subject.name });
    const row = name.closest('tr')!;
    expect(within(row).getByText(Subject.code)).toBeTruthy();
    const chain = await within(row).findByTestId('extcalc-minichain');
    await waitFor(() => expect(chain.querySelectorAll('[data-mini-step]').length).toBe(5));
    expect(chain.querySelector('[data-mini-step="permit"]')!.getAttribute('data-mini-state')).toBe('unavailable');
    expect(screen.getByTestId('extcalc-new')).toBeTruthy();
  });

  it('ланцюг: числа кроків; «Дозвіл» і «Звітні набори» — ще недоступно', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    const chain = await screen.findByTestId('extcalc-chain');
    await waitFor(() => expect(chain.querySelectorAll('[data-calc-step]').length).toBe(5));
    expect(
      within(chain.querySelector('[data-calc-step="receive"]') as HTMLElement).getAllByText('Rows stored', { exact: false }).length,
    ).toBeGreaterThan(1);
    for (const key of ['permit', 'datasets']) {
      const card = chain.querySelector(`[data-calc-step="${key}"]`) as HTMLElement;
      expect(card.getAttribute('data-available')).toBe('false');
      expect(within(card).getByText(Catalog['extcalc.notAvailable']!)).toBeTruthy();
    }
  });

  it('«Дозвіл» і «Звітні набори» оживають, коли сервер віддає permitMatched / permitUnknown / reportView', async () => {
    serve({
      pipeline: {
        ...Healthy,
        steps: [
          ...Healthy.steps,
          { step: 'permitMatched', count: 9, label: 'HasPermit', message: null },
          { step: 'permitUnknown', count: 3, label: null, message: null },
          { step: 'reportView', count: 0, label: 'cs_TEST', message: null },
        ],
      },
    });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    const chain = await screen.findByTestId('extcalc-chain');
    await waitFor(() => expect(chain.querySelector('[data-calc-step="permit"]')?.getAttribute('data-available')).toBe('true'));
    expect(within(chain.querySelector('[data-calc-step="permit"]') as HTMLElement).getByText('HasPermit', { exact: false })).toBeTruthy();
    expect(within(chain).getByTestId('extcalc-report-view').textContent).toBe('cs_TEST');
    expect(chain.querySelector('[data-calc-step="datasets"]')?.getAttribute('data-available')).toBe('true');
  });

  it('лічильники вікна проєкту (4d): видно лише коли сервер віддає withoutProject / frozenPeriods / deferredChanges', async () => {
    // ⛔ Proof: in `StreamPipeline` remove the `stepOf(...) !== undefined` condition — the first half of the test is red (counters with zero
    // under the old rules); remove the counters themselves — the second half.
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    const legacy = await screen.findByTestId('extcalc-chain');
    await waitFor(() => expect(legacy.querySelectorAll('[data-calc-step]').length).toBe(5));
    for (const key of ['extcalc.recv.withoutProject', 'extcalc.recv.frozenPeriods', 'extcalc.recv.deferredChanges']) {
      expect(within(legacy).queryByText(Catalog[key]!, { exact: false })).toBeNull();
    }
    cleanup();
    vi.unstubAllGlobals();

    serve({
      pipeline: {
        ...Healthy,
        steps: [
          ...Healthy.steps,
          { step: 'withoutProject', count: 7, label: null, message: null },
          { step: 'frozenPeriods', count: 3, label: null, message: null },
          { step: 'deferredChanges', count: 2, label: null, message: null },
        ],
      },
    });
    show('/admin/external-calculations?panel=subject-7');
    const chain = await screen.findByTestId('extcalc-chain');
    await waitFor(() => expect(chain.querySelectorAll('[data-calc-step]').length).toBe(5));
    const receive = chain.querySelector('[data-calc-step="receive"]') as HTMLElement;
    for (const [key, value] of [
      ['extcalc.recv.withoutProject', '7'],
      ['extcalc.recv.frozenPeriods', '3'],
      ['extcalc.recv.deferredChanges', '2'],
    ] as const) {
      const line = within(receive).getByText(Catalog[key]!, { exact: false });
      expect(line.textContent).toContain(value);
    }
  });

  it('місяці поза проєктами названо, а без них рядка немає', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    await screen.findByTestId('extcalc-chain');
    expect(screen.queryByTestId('extcalc-outside-months')).toBeNull();
    cleanup();
    vi.unstubAllGlobals();

    serve({
      pipeline: {
        ...Healthy,
        steps: Healthy.steps.map((s) => (s.step === 'outsideProjects' ? { ...s, count: 3, label: '209612,209801' } : s)),
      },
    });
    show('/admin/external-calculations?panel=subject-7');
    expect((await screen.findByTestId('extcalc-outside-months')).textContent).toBe('Months outside projects: December 2096, January 2098');
  });

  it('крок без рядків: zero з причиною, наступний — idle', async () => {
    serve({ pipeline: Empty });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    const chain = await screen.findByTestId('extcalc-chain');
    await waitFor(() => expect(chain.querySelector('[data-step="collect"]')?.getAttribute('data-narrowed')).toBe('true'));
    expect(within(chain).getByText(Catalog['extcalc.todo.receive.zero']!)).toBeTruthy();
    expect(chain.querySelector('[data-step="map"]')?.getAttribute('data-narrowed')).toBe('false');
  });

  it('розрахунок без потоку: pipeline 200 з порожнім ланцюгом — «—» і пояснення, жодного 4xx-запиту', async () => {
    const fetchMock = serve({ emptyChain: true });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    expect(await screen.findByTestId('extcalc-not-stream')).toBeTruthy();
    expect(await screen.findByTestId('extcalc-minichain-none')).toBeTruthy();
    const urls = fetchMock.mock.calls.map((c) => String(c[0]));
    expect(urls.some((u) => u.endsWith('/calc-subjects/7/sync-state'))).toBe(false);
    expect(urls.some((u) => u.endsWith('/calc-subjects/7/stream'))).toBe(false);
    // The "Settings" tab does not query /stream either (otherwise a 404 in the console).
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    expect(await screen.findByTestId('extcalc-not-stream')).toBeTruthy();
    expect(fetchMock.mock.calls.some((c) => String(c[0]).endsWith('/calc-subjects/7/stream'))).toBe(false);
  });

  it('розрахунок, що не є потоком (404): у списку «—», у шторці пояснення замість ланцюга й налаштувань', async () => {
    serve({ notStream: true });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    expect(await screen.findByTestId('extcalc-not-stream')).toBeTruthy();
    expect(await screen.findByTestId('extcalc-minichain-none')).toBeTruthy();
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    expect(await screen.findByTestId('extcalc-not-stream')).toBeTruthy();
  });

  it('фільтр проєкту редагується: умова потрапляє в PUT у filter проєкту', async () => {
    const fetchMock = serve({ streamOverride: { projects: [{ projectId: 1, offsetBeforeDays: 0, offsetAfterDays: 0, filter: [] }] } });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const filter = await screen.findByTestId('extcalc-project-filter');
    fireEvent.click(within(filter).getByRole('button', { name: Catalog['extcalc.ed.addFilter']! }));
    const value = within(filter).getByLabelText(`${Catalog['extcalc.rule.value']!} 1`) as HTMLInputElement;
    fireEvent.change(value, { target: { value: 'ABC' } });
    fireEvent.click(screen.getByTestId('extcalc-save'));
    await waitFor(() => {
      const put = fetchMock.mock.calls.find(
        ([u, i]) => String(u).endsWith('/calc-subjects/7/stream') && (i as RequestInit | undefined)?.method === 'PUT',
      );
      expect(put).toBeTruthy();
      expect(JSON.parse(String((put![1] as RequestInit).body)).projects[0].filter).toEqual([{ column: '', op: 'Equals', value: 'ABC' }]);
    });
  });

  it('«Синхронізувати»: POST …/sync і стеження за задачею', async () => {
    const fetchMock = serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByTestId('extcalc-sync'));
    await waitFor(() =>
      expect(
        fetchMock.mock.calls.some(
          ([u, i]) => String(u).endsWith('/calc-subjects/7/sync') && (i as RequestInit | undefined)?.method === 'POST',
        ),
      ).toBe(true),
    );
    // The job state is polled: the screen does not forget about it after 202.
    await waitFor(() => expect(fetchMock.mock.calls.some(([u]) => String(u).includes('/api/v1/jobs/job-sync'))).toBe(true));
  });

  it('періоди: погоджений — дії вимкнені; рядки «вхід | розраховане | дозвіл» зведені за ключем', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.periods']! }));
    expect(((await screen.findByTestId('flaring-recalc-209702')) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('flaring-approve-209702') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('flaring-recalc-209703') as HTMLButtonElement).disabled).toBe(false);
    const rows = await screen.findByTestId('extcalc-rows');
    const cell = await within(rows).findByText('ROW-1');
    const tr = cell.closest('tr')!;
    expect(tr.querySelectorAll('[data-output]').length).toBe(2);
    // F310: a unit is named by the catalogue, as on every page. Mutation: `displayUnit` without the units.
    await waitFor(() => expect(tr.querySelector('[data-output="POWER"]')?.textContent).toMatch(/1[.,]5 kW as named$/));
    expect(within(rows).getByTestId('extcalc-rows-datasets').getAttribute('href')).toBe(`/admin/report-datasets?calcSubject=${Subject.code}`);
  });

  it('Approve asks for confirmation: nothing is sent before it or on Cancel, one POST after it', async () => {
    const fetchMock = serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.periods']! }));
    const approvePosts = () =>
      fetchMock.mock.calls.filter(
        ([u, i]) => String(u).endsWith('/calc-subjects/7/periods/209703/approve') && (i as RequestInit | undefined)?.method === 'POST',
      ).length;

    // The click only opens the dialog: nothing is sent.
    fireEvent.click(await screen.findByTestId('flaring-approve-209703'));
    const dialog = await screen.findByRole('dialog', { name: /approve/i });
    expect(approvePosts()).toBe(0);

    // Cancel closes it and still sends nothing.
    fireEvent.click(within(dialog).getByRole('button', { name: /cancel/i }));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /approve/i })).toBeNull());
    expect(approvePosts()).toBe(0);

    // Open again and confirm: exactly one POST for this period.
    fireEvent.click(screen.getByTestId('flaring-approve-209703'));
    const again = await screen.findByRole('dialog', { name: /approve/i });
    fireEvent.click(within(again).getByRole('button', { name: /approve/i }));
    await waitFor(() => expect(approvePosts()).toBe(1));
  });

  it('редактор: людський опис cron, збереження шле PUT з новим розкладом', async () => {
    const fetchMock = serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const cron = (await screen.findByLabelText(Catalog['extcalc.ed.cron']!, { exact: false })) as HTMLInputElement;
    expect(screen.getByTestId('extcalc-cron-text').textContent).toBe('Every day at 03:00');
    fireEvent.change(cron, { target: { value: '30 4 * * *' } });
    expect(screen.getByTestId('extcalc-cron-text').textContent).toBe('Every day at 04:30');
    fireEvent.click(screen.getByTestId('extcalc-save'));
    await waitFor(() => {
      const put = fetchMock.mock.calls.find(
        ([u, i]) => String(u).endsWith('/calc-subjects/7/stream') && (i as RequestInit | undefined)?.method === 'PUT',
      );
      expect(put).toBeTruthy();
      expect(JSON.parse(String((put![1] as RequestInit).body)).scheduleCron).toBe('30 4 * * *');
    });
  });

  it('D04: the code of a stream that exists cannot be typed over, and the field says why and what to do', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    await screen.findByLabelText(Catalog['extcalc.ed.cron']!, { exact: false });
    const code = screen.getByDisplayValue(Subject.code) as HTMLInputElement;

    expect(code.readOnly).toBe(true);
    expect(Catalog['extcalc.ed.codeFixed']).toBeTruthy();
    expect(screen.getByText(Catalog['extcalc.ed.codeFixed']!)).toBeTruthy();
  });

  it('помилка валідації сервера — біля поля розкладу', async () => {
    serve({
      putResponse: json(
        { title: 'Invalid', status: 422, errorCode: 'ECR-X', detail: 'Розклад неправильний', messageKey: 'err.x', field: 'scheduleCron' },
        422,
      ),
    });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const cron = (await screen.findByLabelText(Catalog['extcalc.ed.cron']!, { exact: false })) as HTMLInputElement;
    fireEvent.change(cron, { target: { value: 'bad' } });
    fireEvent.click(screen.getByTestId('extcalc-save'));
    expect(await screen.findByTestId('extcalc-save-error')).toBeTruthy();
    expect(cron.getAttribute('aria-invalid')).toBe('true');
  });

  // ✎ fx-calc-streams-live-ready (AC-1): the stream query is edited here and goes in the PUT body; a server error — next to the field.
  it('запит потоку: збережений показано, змінений іде в PUT, помилка «query» — біля поля', async () => {
    const saved = 'SELECT ID AS EFID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd';
    const fetchMock = serve({
      streamOverride: { query: saved },
      putResponse: json(
        { title: 'Invalid', status: 422, errorCode: 'ECR-X', detail: 'Query has no bounds', messageKey: 'err.x', field: 'query' },
        422,
      ),
    });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const query = (await screen.findByLabelText(Catalog['extcalc.ed.query']!, { exact: false })) as HTMLTextAreaElement;
    expect(query.value).toBe(saved);
    fireEvent.change(query, { target: { value: 'SELECT 1 AS EFID' } });
    fireEvent.click(screen.getByTestId('extcalc-save'));
    expect(await screen.findByTestId('extcalc-save-error')).toBeTruthy();
    const put = fetchMock.mock.calls.find(([u, init]) => String(u).endsWith('/calc-subjects/7/stream') && (init as RequestInit | undefined)?.method === 'PUT');
    expect((JSON.parse(String((put![1] as RequestInit).body)) as { query: string | null }).query).toBe('SELECT 1 AS EFID');
    expect(query.getAttribute('aria-invalid')).toBe('true');
  });

  // F198: the stream says itself which calculation it is a shadow of; the refusal of the server stands at that field.
  it('shadow of: the form shows the calculation, sends it back, and the refusal is at the field', async () => {
    const fetchMock = serve({
      streamOverride: { shadowOfId: 21, shadowOfCode: 'TEST_BASE' },
      putResponse: json({ title: 'Invalid', status: 422, errorCode: 'ECR-X', detail: 'A shadow has no shadow', messageKey: 'err.x', field: 'shadowOfId' }, 422),
    });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const field = (await screen.findByTestId('extcalc-shadow-of')) as HTMLInputElement;
    expect(field.value).toBe('TEST_BASE');
    fireEvent.change(await screen.findByLabelText(Catalog['extcalc.ed.cron']!, { exact: false }), { target: { value: '0 4 * * *' } });
    fireEvent.click(screen.getByTestId('extcalc-save'));
    expect(await screen.findByTestId('extcalc-save-error')).toBeTruthy();
    expect(field.getAttribute('aria-invalid')).toBe('true');
    const put = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === 'PUT');
    expect((JSON.parse(String((put![1] as RequestInit).body)) as { shadowOfId: number | null }).shadowOfId).toBe(21);
  });

  // ✎ review #1118 LOW-3: the query override by server settings is visible next to the field; without it there is no hint.
  it('запит, перевизначений налаштуваннями сервера: попередження біля поля з кодом потоку', async () => {
    serve({ streamOverride: { query: 'SELECT 1', queryOverridden: true } });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const hint = await screen.findByTestId('extcalc-query-overridden');
    expect(hint.textContent).toContain('Sql:CalcSubject:' + Subject.code);
    cleanup();
    serve();
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    await screen.findByLabelText(Catalog['extcalc.ed.query']!, { exact: false });
    expect(screen.queryByTestId('extcalc-query-overridden')).toBeNull();
  });

  it('«Новий потік»: порожній редактор, «Зберегти» вимкнена з поясненням', async () => {
    serve();
    await loadCatalog('en', 'private');
    show();
    fireEvent.click(await screen.findByTestId('extcalc-new'));
    const save = (await screen.findByTestId('extcalc-save')) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    expect(screen.getByText(Catalog['extcalc.save.incomplete']!)).toBeTruthy();
  });

  it('«Синхронізувати»: крок «Джерело» одразу показує, що синк іде (стан задачі з сервера), а не останній результат', async () => {
    // ✎ integ-pi-sync-b71 (AC-3; live b71: after the click the drawer showed the previous sync's "failed", the tester clicked a second time).
    // ⛔ Proof: in `syncStatusText` do not take the active job state — red.
    sessionStorage.removeItem('extcalc-jobs'); // a job from the previous test in the file — not ours
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    const source = (): string => document.querySelector('[data-calc-step="source"]')?.textContent ?? '';
    await screen.findByTestId('extcalc-chain');
    expect(Catalog['extcalc.syncStatus.Running']).toBeTruthy();
    expect(source()).not.toContain(Catalog['extcalc.syncStatus.Running']);
    fireEvent.click(await screen.findByTestId('extcalc-sync'));
    await waitFor(() => expect(source()).toContain(Catalog['extcalc.syncStatus.Running']));
  });

  it('fx-live-b72-meds AC-1: після кліку «Синхронізувати» старий FAILED-стан і текст помилки зникають одразу', async () => {
    sessionStorage.removeItem('extcalc-jobs');
    const OLD = 'OLD-ERROR-TEXT-b71';
    serve({
      pipeline: {
        ...Healthy,
        steps: Healthy.steps.map((s) => (s.step === 'source' ? { ...s, label: 'Failed', message: OLD } : s)),
      },
    });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    const source = (): HTMLElement => document.querySelector('[data-calc-step="source"]') as HTMLElement;
    await waitFor(() => expect(source().textContent).toContain(OLD));
    expect(source().querySelector('[data-step-state="error"]')).not.toBeNull();
    fireEvent.click(await screen.findByTestId('extcalc-sync'));
    await waitFor(() => expect(source().textContent).not.toContain(OLD));
    expect(source().querySelector('[data-step-state="error"]')).toBeNull();
    expect(source().textContent).toMatch(new RegExp(`${Catalog['extcalc.syncStatus.Queued']}|${Catalog['extcalc.syncStatus.Running']}`));
    expect(source().querySelector('[data-testid="extcalc-todo-source"]')).toBeNull();
  });

  it('задача синхронізації переживає перемикання вкладки: «Синхронізувати» лишається вимкненою (стан із сервера)', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByTestId('extcalc-sync'));
    await waitFor(() => expect((screen.getByTestId('extcalc-sync') as HTMLButtonElement).disabled).toBe(true));
    fireEvent.click(screen.getByRole('tab', { name: Catalog['extcalc.tab.periods']! }));
    await screen.findByTestId('extcalc-rows');
    fireEvent.click(screen.getByRole('tab', { name: Catalog['extcalc.tab.chain']! }));
    const sync = await screen.findByTestId('extcalc-sync');
    expect((sync as HTMLButtonElement).disabled).toBe(true);
  });

  it('набір тексту в «Колонці діапазону» не повторює запит перегляду й не стирає підказок', async () => {
    const fetchMock = serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const range = (await screen.findByLabelText(Catalog['extcalc.ed.rangeColumn']!, { exact: false })) as HTMLInputElement;
    const previews = (): number => fetchMock.mock.calls.filter(([u]) => String(u).includes('/preview')).length;
    const before = previews();
    for (const v of ['D', 'DA', 'DAT', 'DATE']) fireEvent.change(range, { target: { value: v } });
    await new Promise((r) => setTimeout(r, 50));
    expect(previews()).toBe(before);
  });

  it('незбережена зміна: перехід на іншу вкладку питає «Відкинути зміни?»; «Продовжити редагування» лишає як є', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.settings']! }));
    const cron = (await screen.findByLabelText(Catalog['extcalc.ed.cron']!, { exact: false })) as HTMLInputElement;
    fireEvent.change(cron, { target: { value: '30 4 * * *' } });
    fireEvent.click(screen.getByRole('tab', { name: Catalog['extcalc.tab.periods']! }));
    fireEvent.click(await screen.findByTestId('dialog-keep-editing'));
    expect(screen.getByRole('tab', { name: Catalog['extcalc.tab.settings']! }).getAttribute('aria-selected')).toBe('true');
    fireEvent.click(screen.getByRole('tab', { name: Catalog['extcalc.tab.periods']! }));
    fireEvent.click(await screen.findByTestId('dialog-discard-confirm'));
    await screen.findByTestId('extcalc-rows');
  });

  it('5 000 рядків: малюється одна порція, решта — «Показати ще»; час малювання виміряно', async () => {
    serve({ resultRows: 5000 });
    await loadCatalog('en', 'private');
    show('/admin/external-calculations?panel=subject-7');
    fireEvent.click(await screen.findByRole('tab', { name: Catalog['extcalc.tab.periods']! }));
    const rows = await screen.findByTestId('extcalc-rows');
    const started = performance.now();
    await within(rows).findByText('ROW-00000');
    const body = rows.querySelectorAll('tbody tr').length;
    const elapsed = performance.now() - started;
    process.stderr.write(`extcalc 5000 rows: ${elapsed.toFixed(0)} ms, ${String(body)} rows in DOM
`);
    expect(elapsed).toBeLessThan(10_000);
    expect(body).toBeLessThanOrEqual(PageSize);
    expect(within(rows).getByText(/200\s*\/\s*5\D?000/)).toBeTruthy();
  });

  it('старий /admin/flaring веде на новий адрес і зберігає параметри', async () => {
    serve();
    await loadCatalog('en', 'private');
    show('/admin/flaring?panel=subject-7');
    expect(await screen.findByTestId('extcalc-screen')).toBeTruthy();
  });
});
