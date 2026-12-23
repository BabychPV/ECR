import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ImportPreview } from '@/api/types';
import { ImportPanel } from '@/features/import/ImportPanel';
import { testTheme } from '@/test/render';

/**
 * ✎ B20 (F13 #829, C-3, P3): in a sheet group with copies the same table stands on «Vessel 1» and «Vessel 2», and the review
 * row with only the table name («Vessel data») did not say WHICH sheet will change or be rejected. Now — «Vessel 2 ·
 * Vessel data» (the sheet name is given by the server, `sheetNameL10n`, rule `SheetCopyNaming`); a sheet without copies — as before.
 *
 * ⛔ Red without the fix: `tableOf` took only `tableNameL10n` — both change rows showed «Vessel data», the rejection
 * too; and the change row keys coincided (`T1:R1:C1` on both sheets).
 *
 * ⚠ The preview response is replaced at the `fetch` level (like `ImportPanelReplacesFormula.test.tsx`).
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

async function openPreview(): Promise<HTMLElement> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  const { container } = render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ImportPanel documentId={1} periodKey={202610} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  const input = container.querySelector('input[type="file"]');
  if (!(input instanceof HTMLInputElement)) throw new Error('немає поля вибору файлу');

  await userEvent.upload(input, new File(['x'], 'book.xlsx'));

  return screen.findByRole('dialog');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const vesselData = { values: { en: 'Vessel data' } };
const vessel1 = { values: { en: 'Vessel 1' } };
const vessel2 = { values: { en: 'Vessel 2' } };

describe('ImportPanel: аркуш-копія в рядках перегляду (B20)', () => {
  it('зміни й відмова називають свій аркуш-копію; аркуш без копій — лише таблиця', async () => {
    mockPreview({
      previewToken: 'tok',
      changes: [
        { rowKey: 'R1', columnCode: 'C1', oldValue: 5, newValue: 7, tableCode: 'T1', tableNameL10n: vesselData, sheetNameL10n: vessel1 },
        { rowKey: 'R1', columnCode: 'C1', oldValue: 50, newValue: 51, tableCode: 'T1', tableNameL10n: vesselData, sheetNameL10n: vessel2 },
        { rowKey: 'R1', columnCode: 'C1', oldValue: 1, newValue: 2, tableCode: 'T9', tableNameL10n: { values: { en: 'Flares' } } },
      ],
      rejected: [
        {
          rowKey: 'R2',
          columnCode: 'C1',
          reasonCode: 'ECR-CELL-0422',
          message: 'diagnostic',
          messageKey: 'err.ECR-CELL-0422.importExpectsNumber',
          excelCell: 'A4',
          tableCode: 'T1',
          tableNameL10n: vesselData,
          sheetNameL10n: vessel2,
        },
      ],
      conflicts: [],
      overwritable: [],
    });

    const dialog = await openPreview();
    const rows = within(dialog).getAllByRole('row');
    const firstCells = rows
      .map((row) => row.querySelector('td')?.textContent ?? null)
      .filter((text): text is string => text !== null);

    // Two changes of THE SAME table on different sheets — distinguished; a table without copies — as before.
    expect(firstCells).toEqual(['Vessel 1 · Vessel data', 'Vessel 2 · Vessel data', 'Flares', 'Vessel 2 · Vessel data']);

    // The rejection row is exactly of the «Vessel 2» copy.
    const rejectedRow = rows.find((row) => row.textContent?.includes('A4'));
    expect(rejectedRow?.querySelector('td')?.textContent).toBe('Vessel 2 · Vessel data');
  });

  // fx-small-findings AC-2: a person knows the column by the name over it, not by the code of the template author.
  it('every list names the column as the table does; the code is the hint, and stands alone only where there is no name', async () => {
    const name = { values: { en: 'Emissions · January · t' } };
    const change = { rowKey: 'R1', columnCode: 'EM_01', tableCode: 'T1', tableNameL10n: vesselData, columnNameL10n: name };
    const rejection = { ...change, reasonCode: 'ECR-CELL-0422', message: 'diagnostic', excelCell: 'A4' };
    mockPreview({
      previewToken: 'tok',
      changes: [{ ...change, oldValue: 5, newValue: 1.5, roundedFrom: 1.49 }],
      rejected: [
        { ...rejection, messageKey: 'err.ECR-CELL-0422.importExpectsNumber' },
        { ...rejection, messageKey: 'err.ECR-CELL-4221.importCalculated' },
        { rowKey: '—', columnCode: 'T5', reasonCode: 'ECR-IMP-0422', message: 'diagnostic', messageKey: 'err.ECR-IMP-0422.instanceMissing', tableCode: 'T5' },
      ],
      conflicts: [],
      overwritable: [],
    });

    const dialog = await openPreview();
    const named = within(dialog).getAllByRole('cell', { name: 'Emissions · January · t' });
    // The change, its rounding, the refusal and the skipped calculated cell.
    expect(named.map((cell) => cell.getAttribute('title'))).toEqual(['EM_01', 'EM_01', 'EM_01', 'EM_01']);
    expect(within(dialog).queryByRole('cell', { name: 'EM_01' })).toBeNull();
    expect(within(dialog).getAllByRole('cell', { name: 'T5' })).toHaveLength(2);
  });
});
