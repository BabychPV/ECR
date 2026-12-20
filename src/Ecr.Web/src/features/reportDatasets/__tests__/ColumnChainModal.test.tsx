import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { TestProviders } from '@/test/render';
import { ColumnChainModal } from '../ColumnChainModal';
import type { ColumnChain } from '../api';

/**
 * PI-FLOW-B (`D-600`, AC-4): «Show chain» — dataset column → template column → methodology → its input → PI entity →
 * source; a constant and a join are explained in words; the request goes to the chain endpoint with the column code.
 *
 * ⚠ Mutation: in `ColumnChainModal` do not show `input.collectedBy` (always «entered in the document») — the test is red.
 */
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));

const fetchMock = vi.mocked(apiFetch);

const collector = {
  sourceId: 7, sourceCode: 'PI_AIR', entityId: 70, entityKind: 'TemplateAttribute', ownerCode: 'Flare_T', entityCode: 'Volume', sourceField: 'Value',
};

const chain: ColumnChain = {
  datasetId: 5,
  columnCode: 'Emission',
  fromDraft: true,
  branches: [
    {
      sourceOrdinal: 1, label: null, templateCode: 'HSE400', sheetCode: 'S', tableCode: 'T', mapKind: 'column', value: null, joinKind: null,
      columns: [
        {
          columnCode: 'TONS', found: true, collectedBy: [],
          writtenBy: [{ id: 3, code: 'FLARE_M', outputCode: 'tons', inputs: [{ fieldCode: 'VOL', collectedBy: [collector] }, { fieldCode: 'K', collectedBy: [] }] }],
        },
      ],
    },
    { sourceOrdinal: 2, label: null, templateCode: 'OLD', sheetCode: 'S', tableCode: 'T', mapKind: 'constant', value: '0', joinKind: null, columns: [] },
  ],
};

function Modal(): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return (
    <QueryClientProvider client={client}>
      <TestProviders>
        <ColumnChainModal datasetId={5} column="Emission" dirty onClose={() => undefined} />
      </TestProviders>
    </QueryClientProvider>
  );
}

afterEach(() => {
  cleanup();
  fetchMock.mockReset();
});

describe('PI-FLOW-B: ColumnChainModal', () => {
  it('веде від колонки до методології, її входу, сутності PI і джерела', async () => {
    fetchMock.mockResolvedValue(chain);
    render(<Modal />);

    const column = await screen.findByText((_, el) => el?.getAttribute('data-chain-column') === 'TONS');
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/5/column-chain?column=Emission');
    expect(column.textContent).toContain('FLARE_M');

    const vol = document.querySelector('[data-chain-input="VOL"]');
    expect(vol?.textContent).toContain('PI_AIR');
    expect(vol?.textContent).toContain('Flare_T › Volume');
    expect(vol?.textContent).toContain('Value');

    const k = document.querySelector('[data-chain-input="K"]');
    expect(k?.textContent).not.toContain('PI_AIR');

    const constant = document.querySelector('[data-chain-branch="2"]');
    expect(constant?.textContent).toContain('0');
    expect(constant?.querySelector('[data-chain-column]')).toBeNull();
  });

  // fx-low-followups-1312 (review #1101 LOW): «*» (the script was not analyzed) — «reads all fields», not «Reads *».
  it('вхід «*» показується як «читає всі поля»', async () => {
    fetchMock.mockResolvedValue({
      ...chain,
      branches: [
        {
          ...chain.branches[0],
          columns: [
            {
              ...(chain.branches[0] as { columns: Record<string, unknown>[] }).columns[0],
              writtenBy: [{ id: 3, code: 'FLARE_M', outputCode: 'tons', inputs: [{ fieldCode: '*', collectedBy: [] }] }],
            },
          ],
        },
      ],
    });
    render(<Modal />);

    await screen.findByText((_, el) => el?.getAttribute('data-chain-column') === 'TONS');
    const all = document.querySelector('[data-chain-input="*"]');
    expect(all?.textContent).toMatch(/piflow\.chainInputAll|all fields/i);
    expect(all?.textContent).not.toMatch(/chainReads|chainInputEntered|Reads \*/);
  });

  // integ-calc-pi-3 AC-4: the «External calculation» source branch — the flow, its methodology and where the flow view column comes from.
  it('гілка потоку розрахунку: потік, методологія і вид колонки вʼюхи', async () => {
    fetchMock.mockResolvedValue({
      ...chain,
      branches: [
        {
          sourceOrdinal: 1, label: null, templateCode: '', sheetCode: '', tableCode: '', mapKind: 'column', value: null, joinKind: null, columns: [],
          calcSubject: {
            code: 'FLARE300', name: 'Flares 300', found: true, isActive: true, methodologyId: 7, methodologyCode: 'FLR',
            columnName: 'CO2', columnKind: 'Output', sourceName: 'co2_t',
          },
        },
      ],
    });
    render(<Modal />);

    const branch = await screen.findByText((_, el) => el?.getAttribute('data-chain-calc') === 'FLARE300');
    expect(branch.textContent).toContain('FLARE300');
    expect(branch.textContent).toContain('FLR');
    expect(branch.querySelector('[data-chain-column="CO2"]')?.textContent).toContain('co2_t');
  });
});
