import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { TemplateVersionImpactNote } from '../TemplateVersionImpactNote';

/** Consequences of publishing a template version for report datasets: remarks shown, silence without remarks, a line on refusal. */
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

function Harness({ enabled = true }: { readonly enabled?: boolean }): JSX.Element {
  const [client] = useState(() => new QueryClient());
  return (
    <TestProviders>
      <QueryClientProvider client={client}>
        <TemplateVersionImpactNote templateVersionId={42} enabled={enabled} />
      </QueryClientProvider>
    </TestProviders>
  );
}

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('TemplateVersionImpactNote', () => {
  it('показує зауваги з кодом набору й місцем', async () => {
    fetchMock.mockResolvedValue([
      {
        datasetId: 3,
        datasetCode: 'WaterIntake',
        level: 'Warning',
        sourceOrdinal: 2,
        columnCode: 'Volume',
        messageKey: 'rds.coverage.unknownKeyForTest',
        messageParams: null,
        message: 'Column Volume is gone from the table.',
      },
    ] as never);
    render(<Harness />);

    expect(await screen.findByText('Report datasets are affected')).toBeTruthy();
    expect(screen.getByText('WaterIntake · Source 2 · Volume:')).toBeTruthy();
    expect(screen.getByText('Column Volume is gone from the table.')).toBeTruthy();
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/template-version-impact/42');
  });

  it('без зауваг нічого не показує, а закритий діалог не питає', async () => {
    fetchMock.mockResolvedValue([] as never);
    const { unmount } = render(<Harness />);
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    expect(document.querySelector('[data-template-version-impact]')).toBeNull();
    unmount();

    fetchMock.mockClear();
    render(<Harness enabled={false} />);
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('відмова перевірки — один рядок, а не мовчання', async () => {
    fetchMock.mockRejectedValue(new Error('boom'));
    render(<Harness />);

    expect(await screen.findByText(/Could not check how publishing affects report datasets/)).toBeTruthy();
  });
});
