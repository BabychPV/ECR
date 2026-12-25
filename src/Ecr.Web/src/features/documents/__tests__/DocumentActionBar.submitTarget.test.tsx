import { confirmSubmit } from '@/test/confirmSubmit';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentActionBar } from '../DocumentActionBar';
import { markedMonthColumns } from '@/features/grid/monthColumnStatus';

/**
 * D-441 (AN-128): «Подати» подає НАЙРАНІШИЙ неподаний період у стані Open/Grace (`GET …/submission-target`),
 * а не відкритий на екрані. У лютому з неподаним січнем кнопка — «Подати: січень», попередження «наступний —
 * лютий», клік шле `periodKey = 202601`; ▾ дає вибрати лютий.
 *
 * ⛔ На старому коді кнопка подавала відкритий період (202602) і не мала ні вибору, ні попередження.
 */

const Jan = 202601;
const Feb = 202602;

const CurrentUser = {
  denies: [],
  grants: { 'Project:7': 'Approve' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'author',
};

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

let submits: { periodKey?: number; sheetDefId?: number }[] = [];

function mockFetch(janStatus: string, febStatus = 'Draft'): void {
  submits = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      // ✎ PB2-P2-2: «Затвердити» на поданому аркуші — за відповіддю сервера; тут користувач погоджує.
      if (url.includes('/approver-edit')) return json({ canApproverEdit: true });
      if (url.includes('/api/v1/me')) return json(CurrentUser);

      // ⚠ Раніше за `/submit`: `/submission-target` містить і його.
      if (url.includes('/submission-target')) {
        const janOpen = janStatus === 'Draft' || janStatus === 'Rejected';

        return json({
          targetPeriodKey: janOpen ? Jan : Feb,
          nextPeriodKey: janOpen ? Feb : null,
          periods: [
            { periodKey: Jan, state: 'Grace', sheetStatus: janStatus, submittable: janOpen },
            { periodKey: Feb, state: 'Open', sheetStatus: febStatus, submittable: febStatus === 'Draft' || febStatus === 'Rejected' },
          ],
          monthColumns: [],
        });
      }

      if (url.includes('/submit') && init?.method === 'POST') {
        submits.push(JSON.parse(String(init.body)) as { periodKey?: number; sheetDefId?: number });

        return new Response(null, { status: 204 });
      }

      if (url.includes('/recall')) return json({ canRecall: false });
      if (url.includes('/workflow/history')) return json([]);

      return json(null);
    }),
  );
}

// ✎ fx-doc-workflow-ux AC-0: головна дія іде за ВИБРАНИМ (відкритим на екрані) місяцем — page (за замовчуванням січень).
function show(state = 'Draft', janStatus = 'Draft', febStatus = 'Draft', page = Jan): void {
  mockFetch(janStatus, febStatus);

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, page], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: 1,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: { S1: state },
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentActionBar
          documentId={1}
          periodKey={page}
          sheetDefId={42}
          sheetCode="S1"
          sheetName="Water"
          state={state}
          lock={null}
          readOnly={false}
          language="en"
          canImport={false}
          canExport={false}
          validate={{ loading: false, run: () => undefined }}
          documentItems={[]}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DocumentActionBar: «Подати: <період>» (D-441)', () => {
  // ⛔ Перший у файлі навмисно: `React.lazy` кешує свій модуль на рівні файла, тож лише перший рендер показав би,
  // що ▾ і «Next to submit» домальовуються ПІЗНІШЕ за кнопку. Так і було з лінивим `SubmitPeriodPicker`: група дій
  // розширювалась і переносилась уже після появи «Подати», «More» з'їжджав з-під курсора, клік губився (e2e-stand
  // 39994116932, 40023308269: «Edit access» не з'являвся 45 с). Тепер — один коміт: усе є в ту ж мить, що й кнопка.
  // ✎ doc-head-a2 (макет A″, вада 8): ▾ біля головної дії і «Next to submit» прибрано — рядок дій не змінює ширину з ціллю.
  it('без ▾ і без «наступний — …» поруч із «Подати» (вада 8); інший місяць — у «More»', async () => {
    show();

    await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    expect(screen.queryByRole('button', { name: '⟦workflow.pickSubmitPeriod⟧' })).toBeNull();
    expect(screen.queryByTestId('submit-next-period')).toBeNull();
  });

  it('відкритий січень (неподаний): кнопка подає СІЧЕНЬ і попереджає «наступний — лютий»', async () => {
    show();

    const submit = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    expect(submit.getAttribute('data-period-key')).toBe(String(Jan));
    expect(submit.getAttribute('data-variant')).toBe('filled');

    fireEvent.click(submit);
    await confirmSubmit();

    await waitFor(() => expect(submits).toHaveLength(1));
    expect(submits[0]).toMatchObject({ sheetDefId: 42, periodKey: Jan });
  });

  it('«More» → «Submit another month» дає вибрати інший відкритий період — кнопка подає його', async () => {
    show();

    const submit = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    await waitFor(() => expect(submit.getAttribute('data-period-key')).toBe(String(Jan)));
    fireEvent.click(screen.getByTestId('document-more'));
    expect(await screen.findByText('⟦document.head.more.submitOther⟧')).toBeTruthy();
    const february = await screen.findByTestId('document-submit-pick');
    expect(february.getAttribute('data-period-key')).toBe(String(Feb));
    fireEvent.click(february);

    await waitFor(() => expect(submit.getAttribute('data-period-key')).toBe(String(Feb)));

    fireEvent.click(submit);
    await confirmSubmit();
    await waitFor(() => expect(submits).toHaveLength(1));
    expect(submits[0]).toMatchObject({ periodKey: Feb });
  });

  it('поданий січень: ціль — лютий, вибору немає (один неподаний період)', async () => {
    show('Draft', 'Submitted');

    const submit = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    await waitFor(() => expect(submit.getAttribute('data-period-key')).toBe(String(Feb)));
    expect(screen.queryByRole('button', { name: '⟦workflow.pickSubmitPeriod⟧' })).toBeNull();
    expect(screen.queryByTestId('submit-next-period')).toBeNull();
  });

  it('відкритий аркуш поданий, а інший період ні: головна — одна «Затвердити»; подання іншого — лише в «More»', async () => {
    show('Submitted', 'Draft', 'Submitted', Feb);

    const approve = await screen.findByRole('button', { name: '⟦workflow.approvePeriod (period=February 2026)⟧' });
    expect(approve.getAttribute('data-variant')).toBe('filled');
    await waitFor(() => expect(screen.getByTestId('document-more')).toBeTruthy());
    expect(screen.queryByRole('button', { name: /workflow\.submitPeriod/ })).toBeNull();
    expect(document.querySelectorAll('[data-testid="document-actions"] button[data-variant="filled"]')).toHaveLength(1);
    fireEvent.click(screen.getByTestId('document-more'));
    const other = await screen.findByTestId('document-submit-other');
    expect(other.getAttribute('data-period-key')).toBe(String(Jan));
  });
});

// ✎ fx-doc-workflow-ux AC-0 (A-04): відхилений період, який ПЕРЕГЛЯДАЮТЬ, — повторне подання саме його.
describe('DocumentActionBar: відхилений період, що відкритий на екрані (fx-doc-workflow-ux AC-0)', () => {
  it('лютий Rejected при неподаному січні: головна кнопка — «Подати: лютий», а не січень; «More» лишає вибір січня', async () => {
    show('Rejected', 'Draft', 'Rejected', Feb);

    const submit = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    await waitFor(() => expect(submit.getAttribute('data-period-key')).toBe(String(Feb)));
    expect(submit.getAttribute('data-variant')).toBe('filled');
    fireEvent.click(screen.getByTestId('document-more'));
    expect((await screen.findByTestId('document-submit-pick')).getAttribute('data-period-key')).toBe(String(Jan));
    fireEvent.keyDown(document.activeElement ?? document.body, { key: 'Escape' });

    fireEvent.click(submit);
    await confirmSubmit();
    await waitFor(() => expect(submits).toHaveLength(1));
    expect(submits[0]).toMatchObject({ periodKey: Feb });
  });

  it('вибраний лютий при неподаному січні: видно застереження D-441 «раніший період ще не поданий»; на січні його немає', async () => {
    show('Draft', 'Draft', 'Draft', Feb);
    const hint = await screen.findByTestId('submit-earlier-period');
    expect(hint.textContent).toContain('workflow.submitEarlierPeriod');
    expect(hint.textContent).toContain('January');
    cleanup();

    show('Draft', 'Draft', 'Draft', Jan);
    await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    expect(screen.queryByTestId('submit-earlier-period')).toBeNull();
  });

  it('головна кнопка іде за ВИБРАНИМ місяцем: лютий Draft — лютий, січень Draft — січень', async () => {
    show('Draft', 'Draft', 'Draft', Feb);
    const submit = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    await waitFor(() => expect(submit.getAttribute('data-period-key')).toBe(String(Feb)));
    cleanup();

    show('Draft', 'Draft', 'Draft', Jan);
    const jan = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    await waitFor(() => expect(jan.getAttribute('data-period-key')).toBe(String(Jan)));
  });
});

describe('markedMonthColumns: позначаються лише подані й затверджені колонки своєї таблиці (D-441)', () => {
  it('Submitted/Approved — так; Draft/Rejected і чужа таблиця — ні', () => {
    const marked = markedMonthColumns(
      [
        { tableDefId: 5, columnCode: 'JAN', monthNumber: 1, periodKey: Jan, sheetStatus: 'Submitted', canDecide: false, canRecall: false, canReturn: false },
        { tableDefId: 5, columnCode: 'FEB', monthNumber: 2, periodKey: Feb, sheetStatus: 'Approved', canDecide: false, canRecall: false, canReturn: false },
        { tableDefId: 5, columnCode: 'MAR', monthNumber: 3, periodKey: 202603, sheetStatus: 'Draft', canDecide: false, canRecall: false, canReturn: false },
        { tableDefId: 5, columnCode: 'APR', monthNumber: 4, periodKey: 202604, sheetStatus: 'Rejected', canDecide: false, canRecall: false, canReturn: false },
        { tableDefId: 6, columnCode: 'JAN', monthNumber: 1, periodKey: Jan, sheetStatus: 'Approved', canDecide: false, canRecall: false, canReturn: false },
      ],
      5,
    );

    expect([...marked.entries()]).toEqual([
      ['JAN', 'Submitted'],
      ['FEB', 'Approved'],
    ]);
    expect(markedMonthColumns(undefined, 5).size).toBe(0);
  });
});
