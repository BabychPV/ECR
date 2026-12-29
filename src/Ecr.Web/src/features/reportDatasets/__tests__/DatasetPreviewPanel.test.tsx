import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { DatasetPreviewPanel, previewCellText } from '../DatasetPreviewPanel';
import { specFromTable, type DatasetSourceSchema } from '../draftModel';

/** Data preview: what exactly goes to the server, when the button is disabled and how rows are shown. Texts — from the seed. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));
vi.mock('@/features/projects/allProjects', () => ({
  projectsQuery: {
    queryKey: ['projects'],
    queryFn: () => Promise.resolve({ items: [{ id: 5, code: 'KPO' }], nextCursor: null }),
  },
}));

const fetchMock = vi.mocked(apiFetch);

const schema: DatasetSourceSchema = {
  viewName: 'tbl_Land_Water_Intake',
  exists: true,
  columns: [
    {
      name: 'Volume',
      kind: 'Number',
      typeName: 'decimal',
      isService: false,
      isCompanion: false,
    },
  ],
};
const spec = specFromTable(
  'WaterIntake',
  { en: 'Water intake' },
  null,
  {
    templateCode: 'Land',
    sheetCode: 'Water',
    tableCode: 'Intake',
    shape: 'Wide',
  },
  schema,
);

function open(dirty: boolean): void {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });
  render(
    <TestProviders>
      <QueryClientProvider client={client}>
        <DatasetPreviewPanel datasetId={7} spec={spec} dirty={dirty} />
      </QueryClientProvider>
    </TestProviders>,
  );
}

beforeEach(() => {
  fetchMock.mockResolvedValue({
    columns: ['_PeriodKey', 'Volume'],
    rows: [
      [202601, 12.5],
      [202602, null],
    ],
  } as never);
});
afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('DatasetPreviewPanel', () => {
  it('без проєкту рядків не просить; з проєктом шле проєкт і стелю рядків та показує рядки', async () => {
    const user = userEvent.setup();
    open(false);

    const show = screen.getByRole('button', { name: 'Show rows' });
    expect(show.hasAttribute('disabled')).toBe(true);

    await user.click(screen.getByRole('textbox', { name: 'Project' }));
    await user.click(await screen.findByRole('option', { name: 'KPO' }));
    await user.click(show);

    expect(await screen.findByText('Rows: 2')).toBeTruthy();
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/7/draft/preview', {
      method: 'POST',
      body: JSON.stringify({
        projectId: 5,
        periodFrom: null,
        periodTo: null,
        sourceOrdinal: null,
        top: 200,
      }),
    });
    expect(screen.getByText('12.5')).toBeTruthy();
    expect(screen.getByText('∅')).toBeTruthy();
  });

  it('з незбереженими правками перегляд вимкнений і каже чому', async () => {
    const user = userEvent.setup();
    open(true);

    await user.click(screen.getByRole('textbox', { name: 'Project' }));
    await user.click(await screen.findByRole('option', { name: 'KPO' }));

    expect(screen.getByRole('button', { name: 'Show rows' }).hasAttribute('disabled')).toBe(true);
    expect(screen.getByText(/The preview reads the saved draft/)).toBeTruthy();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('says above the rows that the report views are being rebuilt, or that the last rebuild did not finish', async () => {
    const user = userEvent.setup();
    const answer = { columns: ['_PeriodKey'], rows: [[202601]] };
    fetchMock.mockResolvedValueOnce({ ...answer, viewsRebuildingSince: '2026-12-28T09:30:00Z' } as never);
    open(false);
    await user.click(screen.getByRole('textbox', { name: 'Project' }));
    await user.click(await screen.findByRole('option', { name: 'KPO' }));
    const show = screen.getByRole('button', { name: 'Show rows' });

    await user.click(show);
    expect(await screen.findByText(/have been rebuilding since .*2026/)).toBeTruthy();

    fetchMock.mockResolvedValueOnce({ ...answer, viewsRebuildFailedAt: '2026-12-28T09:50:00Z' } as never);
    await user.click(show);
    expect(await screen.findByText(/did not finish \(.*2026/)).toBeTruthy();
    expect(screen.queryByText(/have been rebuilding/)).toBeNull();

    fetchMock.mockResolvedValueOnce(answer as never);
    await user.click(show);
    await vi.waitFor(() => expect(screen.queryByText(/did not finish/)).toBeNull());
    expect(await screen.findByText('Rows: 1')).toBeTruthy();
  });

  it('каже про журнал безпеки', () => {
    open(false);

    expect(screen.getByText(/Every preview is recorded in the security log/)).toBeTruthy();
  });

  it('значення клітинки: порожнє — позначкою, решта — як є', () => {
    expect(previewCellText(null)).toBe('∅');
    expect(previewCellText(0)).toBe('0');
    expect(previewCellText(false)).toBe('false');
    expect(previewCellText('x')).toBe('x');
  });
});
