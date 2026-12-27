import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { TemplateConnectionsDto } from '@/api/types';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { TemplateConnectionsAnswer, TemplateConnectionsNote } from '../TemplateConnections';

/** fx-publish-connects-columns: the publish dialog says before the press what will be connected; the page shows what was done. */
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

const fetchMock = vi.mocked(apiFetch);
const name = (en: string) => ({ values: { en } });

const Plan: TemplateConnectionsDto = {
  connectedColumns: 12,
  leftColumns: 8,
  connected: [{ sheetNameL10n: name('Boilers'), tableNameL10n: name('Emissions'), methodologyNameL10n: name('Burning of gas'), columns: 12 }],
  left: [
    {
      reason: 'SeveralResults',
      sheetNameL10n: name('Boilers'),
      tableNameL10n: name('Emissions'),
      columnNamesL10n: [name('Soot')],
      columns: 1,
      methodologies: [name('Burning of gas'), name('Burning of oil')],
    },
    {
      reason: 'NoResult',
      sheetNameL10n: name('Losses'),
      tableNameL10n: name('Losses'),
      columnNamesL10n: ['A', 'B', 'C', 'D', 'E'].map(name),
      columns: 7,
      methodologies: [],
    },
  ],
  mixedUnits: [],
};

const MixedUnits = [
  {
    sheetNameL10n: name('Waste'),
    tableNameL10n: name('Totals'),
    namesL10n: ['A', 'B'].map(name),
    formulas: 3,
    unitsL10n: ['kg', 't'].map(name),
    chosenInRows: false,
  },
  {
    sheetNameL10n: name('Losses'),
    tableNameL10n: name('Losses'),
    namesL10n: [name('Total')],
    formulas: 1,
    unitsL10n: [],
    chosenInRows: true,
  },
];

function Harness({ children }: { readonly children: JSX.Element }): JSX.Element {
  const [client] = useState(() => new QueryClient());
  return (
    <TestProviders>
      <MemoryRouter>
        <QueryClientProvider client={client}>{children}</QueryClientProvider>
      </MemoryRouter>
    </TestProviders>
  );
}

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('TemplateConnections', () => {
  it('says how many columns will be connected and which stay empty, by names, why and what to do', async () => {
    fetchMock.mockResolvedValue(Plan as never);
    render(
      <Harness>
        <TemplateConnectionsNote templateVersionId={42} enabled />
      </Harness>,
    );

    expect(await screen.findByText('Will be connected to methodologies: 12')).toBeTruthy();
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/template-versions/42/publish-connections');
    expect(screen.getByText('Boilers · Emissions: Burning of gas (columns: 12)')).toBeTruthy();
    expect(screen.getByText('Stay empty: 8')).toBeTruthy();
    expect(document.querySelector('[data-reason="SeveralResults"]')?.textContent).toContain('Boilers · Emissions: Soot');
    expect(document.querySelector('[data-reason="SeveralResults"]')?.textContent).toContain('Burning of gas, Burning of oil');
    expect(document.querySelector('[data-reason="NoResult"] strong + p')?.textContent).toContain('No published methodology');
    expect(document.querySelector('[data-reason="NoResult"]')?.textContent).toContain('Losses: A, B, C, D, E, and 2 more');
    expect(document.body.textContent).not.toContain('⟦');
  });

  it('is silent when there is nothing to connect, and does not ask while the dialog is closed', async () => {
    fetchMock.mockResolvedValue({ connectedColumns: 0, leftColumns: 0, connected: [], left: [] } as never);
    const { unmount } = render(
      <Harness>
        <TemplateConnectionsNote templateVersionId={42} enabled />
      </Harness>,
    );
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    expect(document.querySelector('[data-template-connections]')).toBeNull();
    unmount();

    fetchMock.mockClear();
    render(
      <Harness>
        <TemplateConnectionsNote templateVersionId={42} enabled={false} />
      </Harness>,
    );
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('names the formulas that combine amounts in different units: sheet, table, column, units, and what to do', async () => {
    fetchMock.mockResolvedValue({ connectedColumns: 0, leftColumns: 0, connected: [], left: [], mixedUnits: MixedUnits } as never);
    render(
      <Harness>
        <TemplateConnectionsNote templateVersionId={42} enabled />
      </Harness>,
    );

    expect(await screen.findByText('Formulas combine or compare amounts in different units: 4')).toBeTruthy();
    const lines = [...document.querySelectorAll('[data-mixed-units] li')].map((line) => line.textContent ?? '');
    expect(lines).toHaveLength(2);
    expect(lines[0]).toContain('Waste · Totals: A, B, and 1 more');
    expect(lines[0]).toContain('kg, t');
    expect(document.querySelector('[data-mixed-units]')?.textContent).toContain('CONVERT');
    expect(lines[1]).toContain('Losses: Total');
    expect(lines[1]).toContain('chosen in each row');
    expect(document.querySelector('[data-connected], [data-left]')).toBeNull();
    expect(document.body.textContent).not.toContain('⟦');
  });

  it('says in one line that the check failed', async () => {
    fetchMock.mockRejectedValue(new Error('no answer'));
    render(
      <Harness>
        <TemplateConnectionsNote templateVersionId={42} enabled />
      </Harness>,
    );
    await waitFor(() => expect(document.querySelector('[data-template-connections="failed"]')).not.toBeNull());
  });

  it('shows what the publication did, where to find the empty columns later, and closes', () => {
    const onClose = vi.fn();
    render(
      <Harness>
        <TemplateConnectionsAnswer connections={{ ...Plan, connectedColumns: 11 }} onClose={onClose} />
      </Harness>,
    );

    expect(screen.getByText('Connected to methodologies: 11')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Consistency issues' }).getAttribute('href')).toBe('/admin/consistency');
    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});
