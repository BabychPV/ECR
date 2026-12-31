import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { TestProviders } from '@/test/render';
import { CoverageCard } from '../CoverageCard';
import { specFromTable, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';

/** Coverage card: the nightly «outside bound» check summary is visible at once; a manual check supersedes it. */
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));

const fetchMock = vi.mocked(apiFetch);

const schema: DatasetSourceSchema = {
  viewName: 'tbl_Land_Water_Intake',
  exists: true,
  columns: [{ name: 'Volume', kind: 'Number', typeName: 'decimal', isService: false, isCompanion: false }],
};

function spec(): DatasetSpec {
  return specFromTable('WaterIntake', { en: 'Water intake' }, null, { templateCode: 'Land', sheetCode: 'Water', tableCode: 'Intake', shape: 'Wide' }, schema);
}

function mockApi(rangeCheck: unknown, manual: unknown = []): void {
  fetchMock.mockImplementation((url: string) => {
    if (url.includes('/range-check')) {
      return Promise.resolve(rangeCheck);
    }

    if (url.includes('/out-of-range-rows')) {
      return Promise.resolve(manual);
    }

    return Promise.resolve([]);
  });
}

function Card(): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return (
    <QueryClientProvider client={client}>
      <TestProviders>
        <CoverageCard datasetId={7} spec={spec()} />
      </TestProviders>
    </QueryClientProvider>
  );
}

async function nightlyBlock(): Promise<HTMLElement> {
  await screen.findByRole('button');
  const block = document.querySelector<HTMLElement>('[data-dataset-range-check]');
  if (block === null) {
    throw new Error('Блоку нічної перевірки немає.');
  }

  return block;
}

describe('CoverageCard — нічна перевірка «поза межею»', () => {
  beforeEach(() => {
    fetchMock.mockReset();
  });
  afterEach(cleanup);

  it('показує знайдені вночі рядки без натискання кнопки', async () => {
    mockApi({
      checkedAt: '2026-12-04T01:00:00Z',
      truncated: false,
      rows: [{ sourceOrdinal: 1, viewName: 'v_T', periodKey: 202607, rows: 3 }],
    });
    render(<Card />);

    const cell = await screen.findByText('July 2026');
    const block = await nightlyBlock();
    expect(block.contains(cell)).toBe(true);
    expect(within(block).getByRole('rowheader').textContent).toContain('1.');
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes('/out-of-range-rows'))).toBe(false);
  });

  it('F392: a source with several periods is named once, and each period stands in one row with its number', async () => {
    mockApi({
      checkedAt: '2026-12-04T01:00:00Z',
      truncated: false,
      rows: [202607, 202608].map((periodKey) => ({ sourceOrdinal: 1, viewName: 'v_T', periodKey, rows: periodKey - 202600 })),
    });
    render(<Card />);

    await screen.findByText('July 2026');
    const block = await nightlyBlock();
    expect(within(block).getAllByRole('rowheader')).toHaveLength(1);
    expect([...block.querySelectorAll('tbody tr')].map((row) => [...row.querySelectorAll('td')].map((cell) => cell.textContent))).toEqual([['July 2026', '7'], ['August 2026', '8']]);
  });

  it('набір, якого нічна перевірка ще не бачила, таблиці не показує', async () => {
    mockApi({ checkedAt: null, truncated: false, rows: [] });
    render(<Card />);

    await vi.waitFor(() => {
      expect(document.querySelector('[data-dataset-range-check]')).not.toBeNull();
    });
    expect(screen.queryByRole('table')).toBeNull();
  });

  it('ручна перевірка заступає нічний підсумок', async () => {
    mockApi(
      { checkedAt: '2026-12-04T01:00:00Z', truncated: false, rows: [{ sourceOrdinal: 1, viewName: 'v_T', periodKey: 202607, rows: 3 }] },
      [{ sourceOrdinal: 1, viewName: 'v_T', periodKey: 202611, rows: 5 }],
    );
    render(<Card />);
    await screen.findByText('July 2026');

    await userEvent.click(screen.getByRole('button'));

    expect(await screen.findByText('November 2026')).toBeTruthy();
    expect(screen.queryByText('July 2026')).toBeNull();
    expect(document.querySelector('[data-dataset-range-check]')).toBeNull();
  });
});
