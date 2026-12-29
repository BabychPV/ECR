import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider, Menu } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { DocumentSummary } from '@/api/types';
import { useVersionMigrationAction } from '@/features/documents/VersionMigrationAction';
import type { VersionMigrationReport } from '@/features/documents/versionMigrationApi';
import { showDone, showWarning } from '@/shared/ui/notify';
import { formatPeriodKey } from '@/shared/format';
import { testTheme } from '@/test/render';

/**
 * «Перенести на нову версію шаблону» (ФВ-7.5): пункт за правом, сухий прогін
 * перед переносом і кнопка переносу, що вмикається лише після звіту «можна».
 *
 * ⛔ Сервер — `fetch`-стаб, як у `BusinessKeyChangeAction.test.tsx`: через тест
 * іде той самий шлях `apiFetch`, що й у продукті.
 */
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
  showWarning: vi.fn(),
}));

const DocumentId = 42;

const Document: DocumentSummary = {
  businessKey: 'DOC-0042',
  createdAt: '2026-01-01T00:00:00Z',
  id: DocumentId,
  nameL10n: null,
  projectId: 7,
  sheetCount: 1,
  sheetStates: { GEN: 'Draft' },
  hasLateEdits: false,
  stepApproverNamesTruncated: false,
};

function me(permissions: string[], grant = 'Manage'): unknown {
  return {
    denies: [],
    grants: { 'Project:7': grant },
    isSimulation: false,
    language: 'en',
    mustChangePassword: false,
    permissions,
    simulatedForUserId: null,
    userId: 9,
    userName: 'tester',
  };
}

function report(overrides: Partial<VersionMigrationReport>): VersionMigrationReport {
  return {
    documentId: DocumentId,
    projectId: 7,
    documentCount: 3,
    fromVersionId: 1,
    fromVersion: '1.0',
    toVersionId: 2,
    toVersion: '2.0',
    mode: 'Safe',
    dryRun: true,
    applied: false,
    canApply: true,
    refusals: [],
    transferredValues: 10,
    lostValues: 0,
    guardedValues: 0,
    lockedSheets: 0,
    lockedSheetsCarried: 0,
    lockedSheetsAffected: 0,
    lockedSheetItemsTruncated: false,
    items: [{ path: 'GEN.T1.C4', kind: 'Added', changeClass: 'Safe', values: 0 }],
    itemsTruncated: false,
    mappingsRemapped: 0,
    mappingsUnmapped: 0,
    otherProjectsOnSourceVersion: 0,
    otherDocumentsOnSourceVersion: 0,
    ...overrides,
  };
}

interface Sent {
  readonly method: string;
  readonly body: { targetVersionId: number; mode: string; dryRun: boolean; async?: boolean; acceptGuardedOverwrite?: boolean } | undefined;
}

const sent: Sent[] = [];

/** Що `GET /jobs/{id}` віддає по черзі (останній елемент повторюється); D-2 RC15B. */
let jobStates: unknown[] = [];
let jobRequests = 0;

function jobStatus(overrides: Record<string, unknown>): unknown {
  return {
    jobId: 'IMigrateDocumentVersionJob-abc',
    state: 'Succeeded',
    percent: 100,
    message: 'Migrated to version 2.0: documents 3, values moved 10',
    error: null,
    ...overrides,
  };
}

function mockServer(
  permissions: string[],
  dryRunReport: VersionMigrationReport,
  grant = 'Manage',
  acceptedReport?: VersionMigrationReport,
): void {
  sent.length = 0;
  jobRequests = 0;
  jobStates = [jobStatus({})];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = String(init?.method ?? 'GET');
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/api/v1/me')) return json(me(permissions, grant));

      if (url.includes('/migrate-version') && method === 'GET') {
        return json({
          projectId: 7,
          currentVersionId: 1,
          currentVersion: '1.0',
          targets: [
            { id: 2, version: '2.0', status: 'Published', presentationRevision: 0, clonedFromVersionId: 1, publishedAt: null },
          ],
        });
      }

      if (url.includes('/migrate-version') && method === 'POST') {
        const body = JSON.parse(String(init?.body)) as Sent['body'];
        sent.push({ method, body });
        if (body?.dryRun === true) {
          return json(body.acceptGuardedOverwrite === true && acceptedReport !== undefined ? acceptedReport : dryRunReport);
        }

        // Перенос (не сухий прогін) іде фоном: 202 з `jobId`, а не звіт.
        return new Response(JSON.stringify({ jobId: 'IMigrateDocumentVersionJob-abc', documentId: DocumentId }), {
          status: 202,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/jobs/')) {
        const state = jobStates[Math.min(jobRequests, jobStates.length - 1)];
        jobRequests += 1;
        return json(state);
      }

      throw new Error(`неочікуваний запит у тесті: ${method} ${url}`);
    }),
  );
}

function Harness(): JSX.Element {
  const action = useVersionMigrationAction({ documentId: DocumentId, document: Document });

  return (
    <div>
      <h1>doc</h1>
      <Menu opened withinPortal={false}>
        <Menu.Target>
          <button type="button">menu</button>
        </Menu.Target>
        <Menu.Dropdown>{action.menuItem}</Menu.Dropdown>
      </Menu>
      {action.dialog}
    </div>
  );
}

function show(
  permissions: string[],
  dryRunReport: VersionMigrationReport,
  grant = 'Manage',
  acceptedReport?: VersionMigrationReport,
): QueryClient {
  mockServer(permissions, dryRunReport, grant, acceptedReport);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <Harness />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

async function openAndPickTarget(): Promise<void> {
  fireEvent.click(await screen.findByRole('menuitem', { name: '⟦documents.migrateVersion⟧' }));

  const select = await screen.findByRole('textbox', { name: '⟦documents.migrateTarget⟧' });
  await waitFor(() => expect((select as HTMLInputElement).disabled).toBe(false));
  fireEvent.click(select);
  fireEvent.click(await screen.findByRole('option', { name: '2.0' }));
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.mocked(showDone).mockClear();
  vi.mocked(showWarning).mockClear();
});

describe('useVersionMigrationAction', () => {
  // P3 (AU-13 pass B): Esc у діалозі повертає фокус кнопці меню, з якого його відкрито (не BODY). Мутація: прибрати
  // `trigger.current?.focus()` у VersionMigrationAction.close - червоніє.
  it('Esc закриває діалог і повертає фокус тригеру меню', async () => {
    show(['Template.Edit'], report({}));
    fireEvent.click(await screen.findByRole('menuitem', { name: '⟦documents.migrateVersion⟧' }));
    const dryRun = await screen.findByTestId('migrate-dry-run');

    fireEvent.keyDown(dryRun, { key: 'Escape' });

    await waitFor(() => expect(screen.queryByTestId('migrate-dry-run')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'menu' })));
  });

  it('без права Template.Edit пункту немає', async () => {
    show(['Document.View'], report({}));

    await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(screen.queryByRole('menuitem', { name: '⟦documents.migrateVersion⟧' })).toBeNull();
  });

  it('Template.Edit без гранта Manage на проєкт (Write, Approve) — пункту немає; з Manage — є', async () => {
    for (const grant of ['Write', 'Approve']) {
      show(['Template.Edit'], report({}), grant);
      await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled());
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(screen.queryByRole('menuitem', { name: '⟦documents.migrateVersion⟧' })).toBeNull();
      cleanup();
    }

    show(['Template.Edit'], report({}), 'Manage');
    expect(await screen.findByRole('menuitem', { name: '⟦documents.migrateVersion⟧' })).toBeDefined();
  });

  it('перенос недоступний до сухого прогону; після звіту «можна» — переносить тим самим вибором', async () => {
    show(['Template.Edit'], report({}));
    await openAndPickTarget();

    const apply = screen.getByTestId('migrate-apply');
    expect((apply as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByTestId('migrate-dry-run'));
    await screen.findByText('⟦documents.migrateCanApply⟧');

    // Перемикач режиму і таблиця змін мають доступні назви (WCAG 1.3.1 / 4.1.2).
    expect(screen.getByRole('radiogroup', { name: '⟦documents.migrateVersionTitle⟧' })).toBeDefined();
    expect(screen.getByRole('table', { name: '⟦documents.migrateVersionTitle⟧' })).toBeDefined();
    expect(sent).toEqual([{ method: 'POST', body: { targetVersionId: 2, mode: 'Safe', dryRun: true, async: false } }]);

    await waitFor(() => expect((apply as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(apply);

    await waitFor(() => expect(sent).toHaveLength(2));
    // D-2: перенос ставиться у ФОН (async), а підсумок приходить повідомленням задачі.
    expect(sent[1]).toEqual({ method: 'POST', body: { targetVersionId: 2, mode: 'Safe', dryRun: false, async: true } });
    await waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledTimes(1));
    expect(vi.mocked(showDone)).toHaveBeenCalledWith('Migrated to version 2.0: documents 3, values moved 10');
  });

  it('D-2: поки задача йде, показано прогрес, кнопки вимкнено; після Succeeded - тост і закриття', async () => {
    show(['Template.Edit'], report({}));
    jobStates = [jobStatus({ state: 'Running', percent: 41, message: 'Moving cell values' }), jobStatus({})];
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));
    await screen.findByText('⟦documents.migrateCanApply⟧');
    await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByTestId('migrate-apply'));

    // Спершу задача "йде", хоч стан ще не приїхав; потім - 41 % і повідомлення стадії.
    const progress = await waitFor(() => {
      const el = document.querySelector('[data-migrate-progress]');
      expect(el).not.toBeNull();
      expect((el as HTMLElement).textContent).toContain('Moving cell values');
      return el as HTMLElement;
    });
    expect(progress.textContent).toContain('documents.migrateRunning');
    expect(progress.textContent).toContain('percent=41');
    expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('migrate-dry-run') as HTMLButtonElement).disabled).toBe(true);
    expect(vi.mocked(showDone)).not.toHaveBeenCalled();

    // Опитування триває до завершення: наступне читання дає Succeeded.
    await waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledTimes(1), { timeout: 5000 });
    expect(jobRequests).toBeGreaterThanOrEqual(2);
  });

  it('D-2: закриття діалогу не губить завершення - кеші скинуто і тост показано вже ПІСЛЯ закриття', async () => {
    const client = show(['Template.Edit'], report({}));
    const invalidate = vi.spyOn(client, 'invalidateQueries');
    jobStates = [jobStatus({ state: 'Running', percent: 41, message: 'Moving cell values' }), jobStatus({})];
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));
    await screen.findByText('⟦documents.migrateCanApply⟧');
    await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByTestId('migrate-apply'));
    await waitFor(() => expect(document.querySelector('[data-migrate-progress]')).not.toBeNull());

    // Людина закриває діалог, поки перенос ще йде.
    fireEvent.click(screen.getByText('⟦common.cancel⟧'));
    await waitFor(() => expect(screen.queryByTestId('migrate-apply')).toBeNull());
    expect(vi.mocked(showDone)).not.toHaveBeenCalled();
    invalidate.mockClear();

    // ⛔ Предмет тесту: завершення відбувається без діалогу (інакше сітки лишились би на старій структурі).
    await waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledTimes(1), { timeout: 5000 });
    expect(vi.mocked(showDone)).toHaveBeenCalledWith('Migrated to version 2.0: documents 3, values moved 10');
    expect(invalidate).toHaveBeenCalled();
  });

  // F183. Mutation: always `showDone` - red: the result that asks for work would be gone in a few seconds.
  it('the result of a move that puts typed numbers at risk stays on the page, also after the dialog was closed', async () => {
    show(
      ['Template.Edit'],
      report({ warnings: [{ code: 'typedNumbersNotRecognised', messageKey: 'documents.migrateWarnTypedNotRecognised' }] }),
    );
    jobStates = [jobStatus({ state: 'Running', percent: 41, message: 'Moving cell values' }), jobStatus({ message: 'Typed numbers: S1.T1.C8' })];
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));
    await screen.findByText('⟦documents.migrateCanApply⟧');
    await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByTestId('migrate-apply'));
    await waitFor(() => expect(document.querySelector('[data-migrate-progress]')).not.toBeNull());
    fireEvent.click(screen.getByText('⟦common.cancel⟧'));

    await waitFor(
      () => expect(vi.mocked(showWarning)).toHaveBeenCalledWith('Typed numbers: S1.T1.C8', 'migration-IMigrateDocumentVersionJob-abc'),
      { timeout: 5000 },
    );
    expect(vi.mocked(showDone)).not.toHaveBeenCalled();
  });

  it('D-2: задача Failed - причина в діалозі, тосту немає, перенос можна повторити', async () => {
    show(['Template.Edit'], report({}));
    jobStates = [jobStatus({ state: 'Failed', percent: 15, error: 'Mode Safe does not carry these changes', message: null })];
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));
    await screen.findByText('⟦documents.migrateCanApply⟧');
    await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByTestId('migrate-apply'));

    const failed = await waitFor(() => {
      const el = document.querySelector('[data-migrate-job-failed]');
      expect(el).not.toBeNull();
      return el as HTMLElement;
    });
    expect(failed.textContent).toContain('documents.migrateJobFailed');
    expect(vi.mocked(showDone)).not.toHaveBeenCalled();
    await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false));
  });

  it('звіт «не можна» показує причину, і перенос лишається вимкненим', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['dataLoss'], lostValues: 5 }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalDataLoss⟧');
    expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true);
  });

  it('LP-32: подані аркуші, перенесені без змін, — повідомлення, не блок; перенос дозволено', async () => {
    show(
      ['Template.Edit'],
      report({
        lockedSheets: 2,
        lockedSheetsCarried: 2,
        lockedSheetsAffected: 0,
        lockedSheetItems: [
          { documentId: 1, sheetCode: 'GEN', periodKey: 202601, status: 'Submitted', affected: false },
        ],
      }),
    );
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await waitFor(() => expect(document.querySelector('[data-migrate-locked-carried]')).not.toBeNull());
    expect(document.querySelector('[data-migrate-can-apply]')).not.toBeNull();
    expect(document.querySelector('[data-migrate-locked-affected]')).toBeNull();
  });

  it('LP-32: зачеплені подані аркуші — перелік із кодом, періодом і статусом; перенос вимкнено', async () => {
    show(
      ['Template.Edit'],
      report({
        canApply: false,
        refusals: ['sheetsLocked'],
        lockedSheets: 1,
        lockedSheetsCarried: 0,
        lockedSheetsAffected: 1,
        lockedSheetItems: [
          { documentId: 1, sheetCode: 'GEN', periodKey: 202601, status: 'Approved', affected: true },
        ],
      }),
    );
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateLockedAffected (count=1)⟧');
    expect(document.querySelector('[data-migrate-locked-affected]')).not.toBeNull();
    expect(
      screen.getByText(`⟦documents.migrateLockedItem (sheet=GEN, period=${formatPeriodKey(202601)}, status=⟦status.sheet.Approved⟧)⟧`),
    ).toBeDefined();
    expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true);
  });

  it('says why the values of an approved month would change, which month and what to do', async () => {
    show(
      ['Template.Edit'],
      report({
        canApply: false,
        refusals: ['lockedMonthsChange'],
        lockedSheets: 1,
        lockedSheetsAffected: 1,
        lockedSheetItems: [{ documentId: 1, sheetCode: 'GEN', periodKey: 202611, status: 'Approved', affected: true }],
      }),
    );
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalLockedMonths⟧');
    expect(screen.queryByText('lockedMonthsChange')).toBeNull();
    expect(
      screen.getByText(`⟦documents.migrateLockedItem (sheet=GEN, period=${formatPeriodKey(202611)}, status=⟦status.sheet.Approved⟧)⟧`),
    ).toBeDefined();
    expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true);
  });

  it('причина grantsNotMapped показується підписом каталогу, а не сирим кодом (ent7 P3-4)', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['grantsNotMapped'] }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalGrantsNotMapped⟧');
    expect(screen.queryByText('grantsNotMapped')).toBeNull();
  });

  it('причина bindingsNotMapped показується підписом каталогу, а не сирим кодом (D-13)', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['bindingsNotMapped'] }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalBindingsNotMapped⟧');
    expect(screen.queryByText('bindingsNotMapped')).toBeNull();
  });

  it('причина methodologyKeysNotMapped показується підписом каталогу, а не сирим кодом (D1)', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['methodologyKeysNotMapped'] }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalMethodologyKeysNotMapped⟧');
    expect(screen.queryByText('methodologyKeysNotMapped')).toBeNull();
  });

  it('причина mappingsNotMapped показується підписом каталогу, а не сирим кодом (D-1)', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['mappingsNotMapped'] }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalMappingsNotMapped⟧');
    expect(screen.queryByText('mappingsNotMapped')).toBeNull();
  });

  it('причина sheetCopiesNotMapped показується підписом каталогу, а не сирим кодом (D-6)', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['sheetCopiesNotMapped'] }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalSheetCopiesNotMapped⟧');
    expect(screen.queryByText('sheetCopiesNotMapped')).toBeNull();
  });

  it('причина assignmentsConflict показується підписом каталогу, а не сирим кодом (D-10-b)', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['assignmentsConflict'] }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalAssignmentsConflict⟧');
    expect(screen.queryByText('assignmentsConflict')).toBeNull();
  });

  it('попередження про інші проєкти на старій версії є, коли їх більше нуля, і не блокує перенос (D-1b P2-3)', async () => {
    show(['Template.Edit'], report({ canApply: true, otherProjectsOnSourceVersion: 2, otherDocumentsOnSourceVersion: 5 }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await waitFor(() => {
      expect(document.querySelector('[data-migrate-other-projects]')).not.toBeNull();
    });
    // Перенос не заблоковано: звіт далі каже «можна».
    expect(document.querySelector('[data-migrate-can-apply]')).not.toBeNull();
  });

  it('без інших проєктів на старій версії попередження немає (D-1b P2-3)', async () => {
    show(['Template.Edit'], report({ canApply: true }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await waitFor(() => {
      expect(document.querySelector('[data-migrate-can-apply]')).not.toBeNull();
    });
    expect(document.querySelector('[data-migrate-other-projects]')).toBeNull();
  });

  it('blockedGrantCount показується рядком із кількістю; без нього рядка немає (ent7 P3-4)', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['grantsNotMapped'], blockedGrantCount: 3 }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    const line = await waitFor(() => {
      const el = document.querySelector('[data-migrate-blocked-grants]');
      expect(el).not.toBeNull();
      return el as HTMLElement;
    });
    expect(line.textContent).toContain('documents.migrateGrantsNotMappedCount');
  });

  it('без blockedGrantCount рядка про заблоковані гранти немає', async () => {
    show(['Template.Edit'], report({ canApply: false, refusals: ['grantsNotMapped'] }));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));

    await screen.findByText('⟦documents.migrateRefusalGrantsNotMapped⟧');
    expect(document.querySelector('[data-migrate-blocked-grants]')).toBeNull();
  });

  it('зміна режиму після звіту знецінює звіт — перенос знову вимкнено', async () => {
    show(['Template.Edit'], report({}));
    await openAndPickTarget();

    fireEvent.click(screen.getByTestId('migrate-dry-run'));
    await screen.findByText('⟦documents.migrateCanApply⟧');
    await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false));

    fireEvent.click(screen.getByText('⟦documents.migrateModePresentation⟧'));

    await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true));
    expect(screen.queryByText('⟦documents.migrateCanApply⟧')).toBeNull();
  });
  describe('ACC-OW: діалог «Перезаписати N значень»', () => {
    const refused = report({
      canApply: false,
      refusals: ['guardedWithData'],
      guardedValues: 221,
      guardedOverwritable: 221,
      guardedOverwriteAccepted: false,
      guardedOverwrittenItems: [{ sheetCode: 'GEN', tableCode: 'T1', rowKey: 'R1', columnCode: 'C4', values: 221 }],
      guardedOverwrittenItemsTruncated: true,
    });
    const accepted = report({ ...refused, canApply: true, refusals: [], guardedOverwriteAccepted: true });

    it('«Так»: сухий прогін із прапором, потім apply async із тим самим прапором', async () => {
      show(['Template.Edit'], refused, 'Manage', accepted);
      await openAndPickTarget();
      fireEvent.click(screen.getByTestId('migrate-dry-run'));

      await screen.findByText('⟦documents.migrateGuardedOverwriteTitle (count=221)⟧');
      expect(screen.getByText('⟦documents.migrateGuardedOverwriteItem (sheet=GEN, table=T1, row=R1, column=C4, values=221)⟧')).toBeDefined();
      expect(document.querySelector('[data-migrate-overwrite-more]')).not.toBeNull();
      expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true);

      fireEvent.click(screen.getByTestId('migrate-overwrite-yes'));
      await waitFor(() => expect(document.querySelector('[data-migrate-overwrite-accepted]')).not.toBeNull());
      expect(sent[1]?.body).toEqual({ targetVersionId: 2, mode: 'Safe', dryRun: true, acceptGuardedOverwrite: true, async: false });
      expect(document.querySelector('[data-migrate-overwrite-offer]')).toBeNull();

      await waitFor(() => expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(false));
      fireEvent.click(screen.getByTestId('migrate-apply'));
      await waitFor(() => expect(sent).toHaveLength(3));
      expect(sent[2]?.body).toEqual({ targetVersionId: 2, mode: 'Safe', dryRun: false, acceptGuardedOverwrite: true, async: true });
    });

    it('«Ні»: пропозиція зникає, відмова лишається, запиту з прапором немає', async () => {
      show(['Template.Edit'], refused, 'Manage', accepted);
      await openAndPickTarget();
      fireEvent.click(screen.getByTestId('migrate-dry-run'));
      await screen.findByTestId('migrate-overwrite-no');

      fireEvent.click(screen.getByTestId('migrate-overwrite-no'));
      await waitFor(() => expect(document.querySelector('[data-migrate-overwrite-offer]')).toBeNull());
      expect(document.querySelector('[data-migrate-refused]')).not.toBeNull();
      expect((screen.getByTestId('migrate-apply') as HTMLButtonElement).disabled).toBe(true);
      expect(sent).toHaveLength(1);

      // «Ні» не липке: повторний сухий прогін знову пропонує перезапис.
      fireEvent.click(screen.getByTestId('migrate-dry-run'));
      await screen.findByTestId('migrate-overwrite-yes');
    });

    it('пропозиція - role=alert, фокус на безпечній дії «Ні»', async () => {
      show(['Template.Edit'], refused, 'Manage', accepted);
      await openAndPickTarget();
      fireEvent.click(screen.getByTestId('migrate-dry-run'));

      const no = await screen.findByTestId('migrate-overwrite-no');
      expect(document.querySelector('[data-migrate-overwrite-offer]')?.getAttribute('role')).toBe('alert');
      await waitFor(() => expect(document.activeElement).toBe(no));
    });

    it('CL-13: після «Ні» фокус на «Сухий прогін», після «Так» - на «Перенести», не на body', async () => {
      show(['Template.Edit'], refused, 'Manage', accepted);
      await openAndPickTarget();
      fireEvent.click(screen.getByTestId('migrate-dry-run'));
      await screen.findByTestId('migrate-overwrite-no');

      fireEvent.click(screen.getByTestId('migrate-overwrite-no'));
      await waitFor(() => expect(document.querySelector('[data-migrate-overwrite-offer]')).toBeNull());
      await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId('migrate-dry-run')));

      fireEvent.click(screen.getByTestId('migrate-dry-run'));
      fireEvent.click(await screen.findByTestId('migrate-overwrite-yes'));
      await waitFor(() => expect(document.querySelector('[data-migrate-overwrite-accepted]')).not.toBeNull());
      await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId('migrate-apply')));
    });

    it('є інші причини або guarded поза формулою - пропозиції немає', async () => {
      show(['Template.Edit'], { ...refused, guardedOverwritable: 100 });
      await openAndPickTarget();
      fireEvent.click(screen.getByTestId('migrate-dry-run'));
      await screen.findByText('⟦documents.migrateRefusalGuarded⟧');
      expect(document.querySelector('[data-migrate-overwrite-offer]')).toBeNull();
      cleanup();

      show(['Template.Edit'], { ...refused, refusals: ['guardedWithData', 'dataLoss'] });
      await openAndPickTarget();
      fireEvent.click(screen.getByTestId('migrate-dry-run'));
      await screen.findByText('⟦documents.migrateRefusalDataLoss⟧');
      expect(document.querySelector('[data-migrate-overwrite-offer]')).toBeNull();
    });
  });
});
