import { describe, it, expect, vi, afterEach, type MockInstance } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ImportPreview } from '@/api/types';
import { ImportPanel } from '../ImportPanel';
import { testTheme } from '@/test/render';
import { showDone } from '@/shared/ui/notify';
import { followRecalculation } from '@/features/grid/useCellPatch';

vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
}));

vi.mock('@/features/grid/useCellPatch', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/grid/useCellPatch')>()),
  followRecalculation: vi.fn(),
}));

/**
 * Import hints (P3): the workbook cell address in every rejection, two reasons
 * `ECR-CELL-4221`, the «Recalculate» hint after apply.
 *
 * ⚠ The server is replaced at the `fetch` level: the subject is what the dialog does with a ready
 * response. How the server tells a stale workbook — `ImportDiffBuilderStaleCalculatedTests`.
 */

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function mockServer(
  preview: ImportPreview,
  results?: () => Response,
  recalcJobId: string | null = null,
): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);

    if (url.includes('/import/preview')) return json(preview);
    if (url.includes('/import/apply')) {
      return json({ appliedCells: 1, rowVersions: {}, validation: [], recalculationJobId: recalcJobId });
    }
    if (url.includes('/calculation-results') && results !== undefined) return results();

    throw new Error(`неочікуваний запит у тесті: ${url}`);
  });

  vi.stubGlobal('fetch', fetchMock);

  return fetchMock;
}

async function openPreview(): Promise<void> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  const { container } = render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ImportPanel documentId={7} periodKey={202609} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  const input = container.querySelector('input[type="file"]');
  if (!(input instanceof HTMLInputElement)) throw new Error('немає поля вибору файлу');

  await userEvent.upload(input, new File(['x'], 'book.xlsx'));
  await screen.findByRole('dialog');
}

/** Mantine toast spy. */
type ShowSpy = MockInstance<typeof notifications.show>;

const oneChange: ImportPreview = {
  previewToken: 'tok',
  changes: [{ rowKey: 'R1', columnCode: 'IN', oldValue: 1, newValue: 2, tableCode: 'T1' }],
  rejected: [],
  conflicts: [],
  overwritable: [],
};

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  vi.mocked(showDone).mockClear();
  vi.mocked(followRecalculation).mockClear();
});

describe('ImportPanel: стеження за задачею формул після Apply (W-1)', () => {
  async function apply(recalcJobId: string | null): Promise<void> {
    mockServer(oneChange, () => json([]), recalcJobId);

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));
    await vi.waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledWith('⟦import.applied⟧'));
  }

  it('W-1: Apply із задачею формул — стеження за нею (documentId/periodKey панелі)', async () => {
    await apply('job-7');

    // ⛔ Mutation: remove the `followRecalculation` call in `onSuccess` — red.
    expect(vi.mocked(followRecalculation)).toHaveBeenCalledWith(expect.anything(), 'job-7', 7, 202609);
  });

  it('W-1: Apply без задачі формул — стеження немає', async () => {
    await apply(null);

    expect(vi.mocked(followRecalculation)).not.toHaveBeenCalled();
  });
});

describe('ImportPanel: відмови перегляду (P3)', () => {
  it('рядок відмови несе і ключ рядка, і адресу комірки книги окремою колонкою', async () => {
    mockServer({
      previewToken: 'tok',
      changes: [],
      rejected: [
        {
          rowKey: 'R17',
          columnCode: 'EMISSION',
          reasonCode: 'ECR-CELL-4221',
          message: 'diag',
          messageKey: 'err.ECR-CELL-4221.importCalculated',
          tableCode: 'T1',
          excelCell: 'F23',
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    const table = screen.getByRole('table');
    expect(within(table).getByRole('columnheader', { name: '⟦import.excelCell⟧' })).toBeTruthy();
    // ⛔ Mutation: bring back `excelCell ?? rowKey` in the row column — `R17` disappears.
    expect(within(table).getByRole('cell', { name: 'R17' })).toBeTruthy();
    expect(within(table).getByRole('cell', { name: 'F23' })).toBeTruthy();
  });

  it('ECR-CELL-4221: застаріла книга і змінена комірка — різні тексти каталогу', async () => {
    mockServer({
      previewToken: 'tok',
      changes: [],
      rejected: [
        {
          rowKey: 'R1',
          columnCode: 'EMISSION',
          reasonCode: 'ECR-CELL-4221',
          message: 'diag',
          messageKey: 'err.ECR-CELL-4221.importCalculatedStale',
          tableCode: 'T1',
          excelCell: 'C3',
        },
        {
          rowKey: 'R2',
          columnCode: 'EMISSION',
          reasonCode: 'ECR-CELL-4221',
          message: 'diag',
          messageKey: 'err.ECR-CELL-4221.importCalculated',
          tableCode: 'T1',
          excelCell: 'C4',
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    const table = screen.getByRole('table');
    // ⛔ Mutation: remove the `importCalculatedStale` branch in `rejectionText` — here
    // there will be the generic `⟦import.rejectedCell⟧`.
    expect(within(table).getByText('⟦err.ECR-CELL-4221.importCalculatedStale⟧')).toBeTruthy();
    expect(within(table).getByText('⟦err.ECR-CELL-4221.importCalculated⟧')).toBeTruthy();
  });

  it('P1 12.11: змінена/перерахована обчислювана комірка — попередження, Apply доступний', async () => {
    mockServer({
      ...oneChange,
      rejected: [
        {
          rowKey: 'LTD-A27',
          columnCode: 'Category1',
          reasonCode: 'ECR-CELL-4221',
          message: 'diag',
          messageKey: 'err.ECR-CELL-4221.importCalculated',
          tableCode: 'T9a_19',
          excelCell: 'H12',
        },
      ],
    });

    await openPreview();

    // ⛔ Mutation: remove `isCalculatedSkip` from the rejection filter — «blocked» appears, Apply is disabled.
    expect(screen.getByTestId('import-calculated-skipped')).toBeTruthy();
    expect(screen.getByText('⟦import.calculatedSkippedHint⟧')).toBeTruthy();
    expect(screen.queryByText('⟦import.blockedTitle⟧')).toBeNull();
    expect(screen.getByRole('button', { name: '⟦import.apply⟧' }).hasAttribute('disabled')).toBe(false);
  });

  it('D1-02: рядок, змінений після експорту, — власний текст конфлікту', async () => {
    mockServer({
      previewToken: 'tok',
      changes: [],
      rejected: [
        {
          rowKey: 'R1',
          columnCode: 'A',
          reasonCode: 'ECR-CELL-0409',
          message: 'diag',
          messageKey: 'err.ECR-CELL-0409.importRowChangedSinceExport',
          tableCode: 'T1',
          excelCell: 'A3',
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    // ✎ AN-114: the «changed after export» conflict — a separate section with
    // an explanation and a choice, not a row of the rejections list.
    // ⛔ Mutation: remove `isRowConflict` — the row returns to the general rejections.
    expect(screen.getByText('⟦import.overwriteTitle⟧')).toBeTruthy();
    expect(screen.getByText('⟦import.overwriteHint⟧')).toBeTruthy();
    expect(screen.queryByText('⟦err.ECR-CELL-0409.importRowChangedSinceExport⟧')).toBeNull();
    expect(within(screen.getByRole('table', { name: 'T1 · R1' })).getByRole('cell', { name: 'A3' })).toBeTruthy();
  });

  it('відмова цілої таблиці без адреси — прочерк, а не порожня комірка', async () => {
    mockServer({
      previewToken: 'tok',
      changes: [],
      rejected: [
        {
          rowKey: '—',
          columnCode: 'T9',
          reasonCode: 'ECR-IMP-0422',
          message: 'diag',
          messageKey: 'err.ECR-IMP-0422.importTableMissing',
          tableCode: 'T9',
          excelCell: null,
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    await openPreview();

    expect(within(screen.getByRole('table')).getAllByRole('cell', { name: '—' }).length).toBe(2);
  });
});

describe('ImportPanel: підказка «Recalculate» після застосування (P3)', () => {
  async function applyWith(results?: () => Response): Promise<ShowSpy> {
    const show = vi.spyOn(notifications, 'show');
    mockServer(oneChange, results);

    await openPreview();
    await userEvent.click(screen.getByRole('button', { name: '⟦import.apply⟧' }));
    await vi.waitFor(() => expect(vi.mocked(showDone)).toHaveBeenCalledWith('⟦import.applied⟧'));

    return show;
  }

  function recalcHintShown(show: ShowSpy): boolean {
    return show.mock.calls.some(([data]) => data.title === '⟦import.recalculateTitle⟧');
  }

  it('числа методологій застаріли — підказка лишається на екрані, доки її не закриють', async () => {
    const show = await applyWith(() =>
      json([{ outputCode: 'CO2', value: 1, unitId: 1, sourceRowKey: 'R1', isStale: true }]),
    );

    // ⛔ Mutation: remove the `calculationResultsStale` call in `onSuccess` — there will be no hint.
    await vi.waitFor(() => expect(recalcHintShown(show)).toBe(true));
    const call = show.mock.calls.find(([data]) => data.title === '⟦import.recalculateTitle⟧');
    expect(call?.[0].autoClose).toBe(false);
  });

  it('числа свіжі — підказки немає', async () => {
    const show = await applyWith(() =>
      json([{ outputCode: 'CO2', value: 1, unitId: 1, sourceRowKey: 'R1', isStale: false }]),
    );

    // Let the numbers request happen: an «absent» check without this would be empty.
    await new Promise((resolve) => setTimeout(resolve, 20));
    // ⛔ Mutation: `results.some(... isStale)` → `true` — the hint will appear here too.
    expect(recalcHintShown(show)).toBe(false);
  });

  it('читання чисел відмовлено (403) — імпорт успішний, підказки й помилки немає', async () => {
    const show = await applyWith(() =>
      json({ title: 'Forbidden', status: 403, code: 'ECR-AUTH-0403' }, 403),
    );

    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(recalcHintShown(show)).toBe(false);
    expect(show.mock.calls.some(([data]) => data.color === 'statusError')).toBe(false);
  });
});

describe('ImportPanel: попередження про книгу (AN-118, R1-02)', () => {
  it('книга без версій рядків і відбитків — попередження каталогу, застосування доступне', async () => {
    mockServer({ ...oneChange, warnings: ['import.outdatedWorkbook'] });

    await openPreview();

    // ⛔ Mutation: remove the `preview.warnings` block from the dialog — both texts disappear.
    expect(screen.getByText('⟦import.warningsTitle⟧')).toBeTruthy();
    expect(screen.getByText('⟦import.outdatedWorkbook⟧')).toBeTruthy();
    expect(screen.getByRole('button', { name: '⟦import.apply⟧' }).hasAttribute('disabled')).toBe(false);
  });

  it('a workbook without the values of other months: said once, the changes can still be applied', async () => {
    mockServer({ ...oneChange, warnings: ['import.otherPeriodsNotCompared'] });

    await openPreview();

    expect(screen.getAllByText('⟦import.otherPeriodsNotCompared⟧')).toHaveLength(1);
    expect(screen.getByRole('button', { name: '⟦import.apply⟧' }).hasAttribute('disabled')).toBe(false);
  });

  it('без попереджень — блоку немає', async () => {
    mockServer(oneChange);

    await openPreview();

    expect(screen.queryByText('⟦import.warningsTitle⟧')).toBeNull();
  });
});
