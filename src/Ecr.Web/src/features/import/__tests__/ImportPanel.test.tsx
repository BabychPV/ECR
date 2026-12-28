import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { act, fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ImportPreview } from '@/api/types';
import { ImportPanel } from '../ImportPanel';
import { importBusyRetry } from '../applyBusyRetry';
import { testTheme } from '@/test/render';
import { showDone } from '@/shared/ui/notify';

vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
}));

/**
 * Import review dialog (`V-10`).
 *
 * ⚠ The preview response is replaced at the `fetch` level: the subject is what the dialog
 * SHOWS from a ready server response, not how the server builds it (that is
 * `ImportRoundTripScenarios` on a real SQL Server).
 */

function mockPreview(preview: ImportPreview): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/import/preview')) {
        return new Response(JSON.stringify(preview), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

async function openPreview(): Promise<void> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  const { container } = render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ImportPanel documentId={1} periodKey={202609} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  const input = container.querySelector('input[type="file"]');
  if (!(input instanceof HTMLInputElement)) throw new Error('немає поля вибору файлу');

  await userEvent.upload(input, new File(['x'], 'book.xlsx'));
  await screen.findByRole('dialog');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ImportPanel: перелік змін і відмов', () => {
  it('рядок зміни називає ТАБЛИЦЮ — ключі R1/C1 однакові в десятках таблиць', async () => {
    mockPreview({
      previewToken: 'tok',
      changes: [
        {
          rowKey: 'R1',
          columnCode: 'C1',
          oldValue: '5',
          newValue: '6',
          tableCode: 'T2',
          tableNameL10n: { values: { en: 'Water intake' } },
        },
      ],
      rejected: [],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    const table = screen.getByRole('table');
    expect(within(table).getByRole('columnheader', { name: '⟦import.table⟧' })).toBeTruthy();
    expect(within(table).getByRole('cell', { name: 'Water intake' })).toBeTruthy();
  });

  it('без назви таблиці показує її код', async () => {
    mockPreview({
      previewToken: 'tok',
      changes: [{ rowKey: 'R1', columnCode: 'C1', oldValue: null, newValue: '6', tableCode: 'T2' }],
      rejected: [],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    expect(within(screen.getByRole('table')).getByRole('cell', { name: 'T2' })).toBeTruthy();
  });

  it('V-10: причина відмови — з каталогу за messageKey, а не серверне речення', async () => {
    mockPreview({
      previewToken: 'tok',
      changes: [],
      rejected: [
        {
          rowKey: 'RTOT',
          columnCode: 'CRO',
          reasonCode: 'ECR-CELL-4221',
          message: 'Комірка обчислюється системою: значення з файлу не застосовується.',
          messageKey: 'err.ECR-CELL-4221.importCalculated',
          tableCode: 'FT1',
        },
        {
          rowKey: 'RTOT',
          columnCode: 'CDEC',
          reasonCode: 'ECR-ACCS-0403',
          message: 'Правило доступу: лише читання.',
          messageKey: 'deny.RowReadOnly',
          tableCode: 'FT1',
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    // ✎ P1 12.11: a computed cell — in the warnings list, a rights rejection — in the rejections list (two tables).
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('⟦err.ECR-CELL-4221.importCalculated⟧')).toBeTruthy();
    expect(within(dialog).getByText('⟦deny.RowReadOnly⟧')).toBeTruthy();
    expect(within(dialog).queryByText(/Правило доступу|обчислюється системою/)).toBeNull();
  });

  it('V-10: значення поза рядками таблиці показано адресою комірки книги', async () => {
    mockPreview({
      previewToken: 'tok',
      changes: [],
      rejected: [
        {
          rowKey: '—',
          columnCode: 'C2',
          reasonCode: 'ECR-ROW-0404',
          message: 'Значення B3 стоїть поза рядками таблиці: імпорт рядків не створює.',
          messageKey: 'err.ECR-ROW-0404.importOutsideRows',
          tableCode: 'T1',
          excelCell: 'B3',
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    const table = screen.getByRole('table');
    expect(within(table).getByRole('cell', { name: 'B3' })).toBeTruthy();
    expect(within(table).getByText('⟦err.ECR-ROW-0404.importOutsideRows⟧')).toBeTruthy();

    // A rejection blocks apply — and the dialog does NOT say «the file matches the sheet».
    expect(screen.queryByText('⟦import.noChanges⟧')).toBeNull();
    expect(screen.getByRole('button', { name: '⟦import.apply⟧' }).hasAttribute('disabled')).toBe(true);
  });
});

describe('ImportPanel: індикація за тривалістю розбору книги (ФВ-14.26)', () => {
  /**
   * Preview whose response the test returns when it decides to.
   *
   * ⚠ `fireEvent`, not `userEvent`: under fake timers `userEvent` waits for
   * its own delays and would hang.
   */
  function slowPreview(): { finish: () => void; pick: () => void } {
    let finish = (): void => undefined;

    vi.stubGlobal(
      'fetch',
      vi.fn(
        () =>
          new Promise<Response>((resolve) => {
            finish = () =>
              resolve(
                new Response(
                  JSON.stringify({ previewToken: 'tok', changes: [], rejected: [], conflicts: [], overwritable: [] } satisfies ImportPreview),
                  { status: 200, headers: { 'Content-Type': 'application/json' } },
                ),
              );
          }),
      ),
    );

    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const { container } = render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <ImportPanel documentId={1} periodKey={202609} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const input = container.querySelector('input[type="file"]');
    if (!(input instanceof HTMLInputElement)) throw new Error('немає поля вибору файлу');

    return {
      finish: () => finish(),
      pick: () => fireEvent.change(input, { target: { files: [new File(['x'], 'book.xlsx')] } }),
    };
  }

  const pickButton = (): HTMLElement => screen.getByRole('button', { name: '⟦import.pick⟧' });

  async function advance(ms: number): Promise<void> {
    await act(async () => {
      await vi.advanceTimersByTimeAsync(ms);
    });
  }

  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('ФВ-14.26: повільний розбір — 99 мс нічого, 150 мс стан кнопки, 1.5 с текст', async () => {
    const preview = slowPreview();
    preview.pick();

    await advance(99);
    expect(pickButton().hasAttribute('data-loading')).toBe(false);
    expect(screen.queryByTestId('duration-progress')).toBeNull();

    await advance(51);
    expect(pickButton().hasAttribute('data-loading')).toBe(true);
    expect(screen.queryByTestId('duration-progress')).toBeNull();

    await advance(1350);
    expect(screen.getByTestId('duration-progress').textContent).toBe('⟦common.loading⟧');

    preview.finish();
    await advance(10);

    // The response arrived — the indicator faded, the review is open.
    expect(screen.getByRole('dialog')).toBeTruthy();
    expect(screen.queryByTestId('duration-progress')).toBeNull();
    expect(pickButton().hasAttribute('data-loading')).toBe(false);
  });

  it('ФВ-14.26: швидкий розбір (50 мс) не блимає спінером на кнопці', async () => {
    const preview = slowPreview();
    preview.pick();

    await advance(50);
    // ⛔ Mutation: `loading={load.isPending}` (as it was before) — here it is `true`.
    expect(pickButton().hasAttribute('data-loading')).toBe(false);

    preview.finish();
    await advance(2000);

    expect(screen.getByRole('dialog')).toBeTruthy();
    expect(pickButton().hasAttribute('data-loading')).toBe(false);
    expect(screen.queryByTestId('duration-progress')).toBeNull();
  });
});

describe('ImportPanel: четвертий раунд (F-01, F-06)', () => {
  it('F-06: відмова типу показана текстом каталогу, Apply вимкнено', async () => {
    mockPreview({
      previewToken: 'tok',
      changes: [],
      rejected: [
        {
          rowKey: 'R1',
          columnCode: 'A',
          reasonCode: 'ECR-CELL-0422',
          message: 'The value does not match the column type (err.ECR-CELL-0422.expectsNumber).',
          messageKey: 'err.ECR-CELL-0422.importExpectsNumber',
          tableCode: 'T1',
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    const table = screen.getByRole('table');
    expect(within(table).getByText('⟦err.ECR-CELL-0422.importExpectsNumber⟧')).toBeTruthy();

    // ⛔ T3-06: no raw reason code in the human text (mutation: bring back `({reasonCode})` - red).
    expect(within(table).queryByText(/\(ECR-CELL-0422\)/)).toBeNull();

    // The code for support is not lost: a separate small element, not part of the sentence and not the messageKey.
    const code = within(table).getByTestId('import-reason-code');
    expect(code.textContent).toBe('ECR-CELL-0422');
    expect(code.closest('td')?.textContent).not.toContain('(');
    expect(screen.getByRole('button', { name: '⟦import.apply⟧' }).hasAttribute('disabled')).toBe(true);
  });

  it('F-01: 202 з jobId — «у фоні, дивись My tasks», а не «застосовано»', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);

        if (url.includes('/import/preview')) {
          return new Response(
            JSON.stringify({
              previewToken: 'tok',
              changes: [{ rowKey: 'R1', columnCode: 'A', oldValue: null, newValue: 1, tableCode: 'T1' }],
              rejected: [],
              conflicts: [],
              overwritable: [],
            } satisfies ImportPreview),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          );
        }

        if (url.includes('/import/apply')) {
          return new Response(JSON.stringify({ jobId: 'IExcelImportJob-1' }), {
            status: 202,
            headers: { 'Content-Type': 'application/json' },
          });
        }

        throw new Error(`неочікуваний запит у тесті: ${url}`);
      }),
    );

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));

    // ⛔ Mutation: remove the `isQueued` branch — here it will be `⟦import.applied⟧`.
    await vi.waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledWith('⟦import.queued⟧'));
    expect(vi.mocked(showDone)).not.toHaveBeenCalledWith('⟦import.applied⟧');
  });

  // Mutation: await the list of jobs before the message.
  it('F318: the message and the following of a queued import do not wait for the list of jobs', async () => {
    vi.mocked(showDone).mockClear();
    const followed: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        const json = (body: unknown, status = 200): Response =>
          new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
        if (url.includes('/import/preview')) {
          return json({
            previewToken: 'tok',
            changes: [{ rowKey: 'R1', columnCode: 'A', oldValue: null, newValue: 1, tableCode: 'T1' }],
            rejected: [],
            conflicts: [],
            overwritable: [],
          } satisfies ImportPreview);
        }
        if (url.includes('/import/apply')) return json({ jobId: 'IExcelImportJob-2' }, 202);
        followed.push(url);
        return json({ jobId: 'IExcelImportJob-2', state: 'Running', percent: 1 });
      }),
    );
    const invalidate = vi.spyOn(QueryClient.prototype, 'invalidateQueries').mockReturnValue(new Promise<void>(() => undefined));
    try {
      await openPreview();
      await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));

      await vi.waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledWith('⟦import.queued⟧'));
      await vi.waitFor(() => expect(followed.some((url) => url.includes('IExcelImportJob-2'))).toBe(true), { timeout: 10_000 });
    } finally {
      invalidate.mockRestore();
    }
  });
});

describe('ImportPanel: застосування впирається в блокування аркуша (ECR-DOC-4091)', () => {
  /*
   * ⚠ Import apply takes the sheet lock (`SheetEditGate`); while
   * the sheet is being submitted (or saved/recalculated), the server after waiting
   * responds `409 ECR-DOC-4091` with `messageKey` and `detail` ALREADY assembled from
   * the catalogue in the user's language (`ExceptionHandlingMiddleware`,
   * `SheetEditGateTimeoutTests`). The person must see exactly this text —
   * «the sheet is being submitted right now, try again in a moment» — not a bare «Conflict».
   *
   * ⛔ Mutation: replace the apply `onError: showApiError` with a generic
   * error (`() => showApiError(new Error('x'))`) — here it will be
   * `⟦state.errorTitle⟧` instead of the catalogue text.
   */
  const DefaultRetryDelays = [...importBusyRetry.delaysMs];

  beforeEach(() => {
    // Z1-02: `sheetBeingSubmitted` is repeated by itself; without waiting, so the test does not wait seconds.
    importBusyRetry.delaysMs = [0, 0, 0];
  });

  afterEach(() => {
    vi.restoreAllMocks();
    importBusyRetry.delaysMs = [...DefaultRetryDelays];
  });

  it.each([
    [
      'err.ECR-DOC-4091.sheetBeingSubmitted',
      'This sheet is being submitted right now. Your changes were not saved; try again in a moment.',
    ],
    [
      'err.ECR-DOC-4091.sheetBeingEdited',
      'This sheet is being saved or recalculated right now. The sheet was not submitted; try again in a moment.',
    ],
  ])('409 з %s — у тості текст каталогу, не загальна помилка', async (messageKey, catalogText) => {
    const show = vi.spyOn(notifications, 'show');

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);

        if (url.includes('/import/preview')) {
          return new Response(
            JSON.stringify({
              previewToken: 'tok',
              changes: [{ rowKey: 'R1', columnCode: 'A', oldValue: null, newValue: 1, tableCode: 'T1' }],
              rejected: [],
              conflicts: [],
              overwritable: [],
            } satisfies ImportPreview),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          );
        }

        if (url.includes('/import/apply')) {
          return new Response(
            JSON.stringify({
              type: 'https://ecr/errors/ECR-DOC-4091',
              title: 'Conflict',
              status: 409,
              detail: catalogText,
              errorCode: 'ECR-DOC-4091',
              correlationId: 'corr-1',
              messageKey,
            }),
            { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }

        throw new Error(`неочікуваний запит у тесті: ${url}`);
      }),
    );

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));

    await vi.waitFor(() =>
      expect(show).toHaveBeenCalledWith(expect.objectContaining({ color: 'statusError', message: catalogText })),
    );
    expect(show).not.toHaveBeenCalledWith(expect.objectContaining({ message: '⟦state.errorTitle⟧' }));
    expect(vi.mocked(showDone)).not.toHaveBeenCalledWith('⟦import.applied⟧');

    // The review stays open — the person can repeat the apply.
    expect(screen.getByRole('dialog')).toBeTruthy();
  });
});

describe('ImportPanel: «все або нічого» — 403 ECR-ACCS-0403 importDeniedCells (RC21 EA-6)', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('403 несе локалізований текст із кількістю заборонених комірок, а не загальну помилку', async () => {
    const show = vi.spyOn(notifications, 'show');
    const detail =
      'The file was refused as a whole: it contains 2 cell(s) you are not allowed to change under your assignment. Nothing was written.';

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);

        if (url.includes('/import/preview')) {
          return new Response(
            JSON.stringify({
              previewToken: 'tok',
              changes: [{ rowKey: 'R2', columnCode: 'A', oldValue: null, newValue: 6, tableCode: 'T1' }],
              rejected: [],
              conflicts: [],
              overwritable: [],
            } satisfies ImportPreview),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          );
        }

        if (url.includes('/import/apply')) {
          return new Response(
            JSON.stringify({
              type: 'https://ecr/errors/ECR-ACCS-0403',
              title: 'Forbidden',
              status: 403,
              detail,
              errorCode: 'ECR-ACCS-0403',
              correlationId: 'corr-1',
              messageKey: 'err.ECR-ACCS-0403.importDeniedCells',
              deniedCount: '2',
              shownCount: '1',
              cells: [{ tableCode: 'T1', rowKey: 'R1', columnCode: 'A', excelCell: 'A3', messageKey: 'deny.NotAssignedToYou' }],
            }),
            { status: 403, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }

        throw new Error(`неочікуваний запит у тесті: ${url}`);
      }),
    );

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));

    // ⛔ Mutation: replace the apply `onError: showApiError` with a generic error — here it will be
    // `⟦state.errorTitle⟧` without the number of forbidden cells.
    await vi.waitFor(() =>
      expect(show).toHaveBeenCalledWith(expect.objectContaining({ color: 'statusError', message: detail })),
    );
    expect(show).not.toHaveBeenCalledWith(expect.objectContaining({ message: '⟦state.errorTitle⟧' }));
    expect(vi.mocked(showDone)).not.toHaveBeenCalledWith('⟦import.applied⟧');
    expect(screen.getByRole('dialog')).toBeTruthy();
  });
});

describe('ImportPanel: синхронне застосування повторює 409 sheetBeingSubmitted (Z1-02)', () => {
  const Default = [...importBusyRetry.delaysMs];

  beforeEach(() => {
    importBusyRetry.delaysMs = [0, 0, 0];
  });

  afterEach(() => {
    vi.restoreAllMocks();
    importBusyRetry.delaysMs = [...Default];
  });

  function busy(messageKey = 'err.ECR-DOC-4091.sheetBeingSubmitted'): Response {
    return new Response(
      JSON.stringify({
        type: 'https://ecr/errors/ECR-DOC-4091',
        title: 'Conflict',
        status: 409,
        detail: 'busy',
        errorCode: 'ECR-DOC-4091',
        correlationId: 'corr-1',
        messageKey,
      }),
      { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
    );
  }

  function serve(applies: () => Response): { applyCalls: () => number } {
    let calls = 0;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);

        if (url.includes('/import/preview')) {
          return new Response(
            JSON.stringify({
              previewToken: 'tok',
              changes: [{ rowKey: 'R1', columnCode: 'A', oldValue: null, newValue: 1, tableCode: 'T1' }],
              rejected: [],
              conflicts: [],
              overwritable: [],
            } satisfies ImportPreview),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          );
        }

        if (url.includes('/import/apply')) {
          calls += 1;

          return applies();
        }

        return new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } });
      }),
    );

    return { applyCalls: () => calls };
  }

  it('два 409 sheetBeingSubmitted, потім 200: застосовано без участі людини, помилки немає', async () => {
    const show = vi.spyOn(notifications, 'show');
    let n = 0;
    const server = serve(() => {
      n += 1;

      return n <= 2
        ? busy()
        : new Response(JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
    });

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));

    // ⛔ Mutation: remove `withSheetBusyRetry` — the first 409 immediately gives an error toast, no `import.applied`.
    await vi.waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledWith('⟦import.applied⟧'));
    expect(server.applyCalls()).toBe(3);
    expect(show).not.toHaveBeenCalledWith(expect.objectContaining({ color: 'statusError' }));
  });

  it('data that are busy once (lockTimeout): applied without the person, no error shown', async () => {
    const show = vi.spyOn(notifications, 'show');
    let n = 0;
    const server = serve(() => {
      n += 1;

      return n === 1
        ? busy('err.ECR-DOC-4091.lockTimeout')
        : new Response(JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
    });

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));

    await vi.waitFor(() => expect(server.applyCalls()).toBe(2));
    expect(show).not.toHaveBeenCalledWith(expect.objectContaining({ color: 'statusError' }));
  });

  it('постійний 409: рівно 1 + 3 спроби, далі людині показано відмову', async () => {
    const show = vi.spyOn(notifications, 'show');
    const server = serve(() => busy());

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));

    await vi.waitFor(() =>
      expect(show).toHaveBeenCalledWith(expect.objectContaining({ color: 'statusError' })),
    );
    expect(server.applyCalls()).toBe(4);
  });
});
