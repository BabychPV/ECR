import type { JSX, ReactNode } from 'react';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { seedSlice } from '@/features/grid/paging/__tests__/paging.fixtures';
import { testTheme } from '@/test/render';
import { permitHistoryKey } from '../api';
import { CellSplitDialogHost } from '../CellSplitDialogHost';
import { HeaderPermitSection } from '../HeaderPermitSection';
import { HeaderSplitDialog } from '../HeaderSplitDialog';
import type { HeaderSplitLine } from '../headerSplitModel';
import { RowPermitSection } from '../RowPermitSection';
import { historyOf, seaWaterRow } from './historyFixture';

/**
 * F381: permits and the parts of a month are addressed by the codes of columns and fields. A window that was open while the page under it was read
 * anew says the version it was opened under, is refused, keeps what was typed, and says the new one only with the person's next press.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => key,
}));

const sent = vi.fn();
const history = historyOf(seaWaterRow());
vi.mock('@/features/permits/history/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/permits/history/api')>()),
  saveCellSplits: (_id: number, body: { items: unknown[] }) => sent(body.items[0]) as unknown,
  addRowPermit: (_id: number, body: unknown) => sent(body) as unknown,
  undoRowPermit: (_id: number, body: unknown) => sent(body) as unknown,
  addHeaderPermit: (_id: number, body: unknown) => sent(body) as unknown,
  undoHeaderPermit: (_id: number, body: unknown) => sent(body) as unknown,
}));

const Former = 10;
const Now = 11;
const Later = 12;
const refusal = new EcrApiError({
  type: 'about:blank', title: 'Conflict', status: 409, errorCode: 'ECR-DOC-4091', correlationId: 'c',
  extensions2: { messageKey: 'err.ECR-DOC-4091.structureChanged' },
} as never);
const versions = (): unknown[] => sent.mock.calls.map(([body]) => (body as { templateVersionId?: number }).templateVersionId);

const sliceOf = (templateVersionId: number): TableSliceDto => ({
  tableInstanceId: 41, periodKey: 202602, templateVersionId,
  columns: [
    { code: 'Permit', dataType: 'Lookup', lookupRegistryDefId: 90, header: 'Permit', unitSymbol: null },
    { code: 'Feb', dataType: 'Decimal', lookupRegistryDefId: null, header: 'Feb', unitSymbol: null },
  ],
  rows: [{ rowKey: 'R1', label: 'Sea Water Intake', rowVersion: 'V', cells: { Feb: '12.4' } }],
} as unknown as TableSliceDto);

afterEach(() => {
  cleanup();
  sent.mockReset();
});

function show(ui: (version: number) => ReactNode): { readAnew: (version?: number) => void } {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
  client.setQueryData(permitHistoryKey(3, 202602), { ...history, header: [{ fieldCode: 'NO', permits: seaWaterRow().permits }] });
  client.setQueryData(queryKeys.registries.lookupTargets(), [{ id: 90, code: 'PRM', kind: 'PermitType', nameL10n: {} }]);
  client.setQueryData([...queryKeys.registries.entries('PRM'), 'document', 3], [
    { id: 11, code: 'E1', display: 'KZ04', validFrom: '2021-02-15', validTo: '2026-02-14' },
    { id: 12, code: 'E2', display: 'KZ05', validFrom: '2026-02-15', validTo: '2031-02-14' },
  ]);
  const page = (version: number): JSX.Element => {
    seedSlice(client, sliceOf(version));

    return <MantineProvider theme={testTheme}><QueryClientProvider client={client}>{ui(version)}</QueryClientProvider></MantineProvider>;
  };
  const { rerender } = render(page(Former));

  return { readAnew: (version = Now) => rerender(page(version)) };
}

const line = {
  row: seaWaterRow(), table: { tableInstanceId: 41, tableNameL10n: { values: { en: 'Water' } } }, columnCode: 'Feb',
  month: seaWaterRow().splitMonths[0]!, cell: seaWaterRow().splitMonths[0]!.cells[0]!, needsSplit: true,
} as unknown as HeaderSplitLine;
const cell = {
  tableInstanceId: 41, periodKey: 202602, rowKey: 'R1', rowLabel: 'Sea Water Intake', columnCode: 'Permit', isCalculated: false, isReadOnly: false, value: '11',
};
const target = { documentId: 3, periodKey: 202602, tableInstanceId: 41, tableDefId: 701, sheetCopyId: null, rowKey: 'R1', columnCode: 'Feb' };
const rowSection = (): JSX.Element => <RowPermitSection documentId={3} periodKey={202602} tableDefId={701} sheetCopyId={null} cell={cell} />;
const headerSection = (version: number): JSX.Element => (
  <HeaderPermitSection documentId={3} periodKey={202602} fieldCode="NO" registryCode="PRM" currentEntryId={11} canEdit templateVersionId={version} />
);

const typeParts = (): Promise<void> => {
  const inputs = within(screen.getByRole('dialog')).getAllByRole('textbox');
  fireEvent.change(inputs[0]!, { target: { value: '5' } });
  fireEvent.change(inputs[1]!, { target: { value: '7' } });

  return Promise.resolve();
};
const pickPermit = async (): Promise<void> => {
  fireEvent.click(screen.getByRole('button', { name: /permits\.history\.add$/ }));
  fireEvent.click(screen.getByRole('textbox', { name: 'permits.history.permit' }));
  fireEvent.click(await screen.findByRole('option', { name: /KZ05/ }));
};
const values = (): string[] => screen.getAllByRole<HTMLInputElement>('textbox').map((input) => input.value);

describe('F381: the version of a window for permits', () => {
  it.each<[string, (version: number) => ReactNode, () => Promise<void>, string]>([
    ['parts of a month', () => <CellSplitDialogHost target={target} />, typeParts, 'permits.split.save'],
    ['parts of many rows', (version) => (
      <HeaderSplitDialog documentId={3} periodKey={202602} lines={[line]} current={[line]} slices={new Map([[41, sliceOf(version)]])} onClose={vi.fn()} />
    ), typeParts, 'permits.split.save'],
    ['permit of a row', rowSection, pickPermit, 'permits.history.addSubmit'],
    ['permit of the header', headerSection, pickPermit, 'permits.history.addSubmit'],
  ])('%s: that of the opening; after the refusal what was typed stays, and the next press says the new one', async (_name, ui, type, save) => {
    sent.mockRejectedValueOnce(refusal).mockRejectedValue(new EcrApiError({ type: 'about:blank', title: 'Busy', status: 503, errorCode: 'ECR-SYS-0503', correlationId: 'c' } as never));
    const { readAnew } = show(ui);
    await type();
    const typed = values();
    readAnew();

    fireEvent.click(screen.getByRole('button', { name: save }));
    await waitFor(() => expect(versions()).toEqual([Former]));
    await screen.findByText('ECR-DOC-4091', { exact: false });
    expect(values()).toEqual(typed);

    fireEvent.click(screen.getByRole('button', { name: save }));
    await waitFor(() => expect(versions()).toEqual([Former, Now]));

    // That press was of the version shown then. A move after it is refused again, whatever the press itself was answered.
    readAnew(Later);
    await waitFor(() => expect(screen.getByRole('button', { name: save }).hasAttribute('disabled')).toBe(false));
    fireEvent.click(screen.getByRole('button', { name: save }));
    await waitFor(() => expect(versions()).toEqual([Former, Now, Now]));
  });

  it.each<[string, (version: number) => ReactNode]>([['row', rowSection], ['header', headerSection]])('undo of a permit of the %s says the version shown', async (_name, ui) => {
    sent.mockResolvedValue({});
    show(ui);
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.undo' }));

    await waitFor(() => expect(versions()).toEqual([Former]));
  });
});
