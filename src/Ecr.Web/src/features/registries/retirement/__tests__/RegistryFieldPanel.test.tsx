import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import { testTheme } from '@/test/render';
import { RegistryFieldPanel } from '../RegistryFieldPanel';

/**
 * The panel of a field: the refusal stands where the button is, and a field that nothing blocks can be retired.
 * Invented registry and field names.
 */
configure({ asyncUtilTimeout: 10_000 });

const Field: components['schemas']['RegistryFieldDto'] = {
  id: 4,
  code: 'OLD_AREA',
  nameL10n: { values: { en: 'Old area code' } },
  dataType: 'Text',
  isRequired: false,
  isScopeField: false,
  lookupRegistryDefId: null,
  unitId: null,
};

function serve(
  refusals: readonly { messageKey: string; params: Record<string, string> }[],
  uses: readonly { kind: string; id: string; label: string; route: null }[] = [],
): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url;
      const body = url.endsWith('/fields/OLD_AREA/usage')
        ? { fieldCode: 'OLD_AREA', retiredAt: null, entriesWithValue: 48, definitionVersion: 3, uses, refusals }
        : {};
      return Promise.resolve(new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } }));
    }),
  );
}

function show(blocked: string | null = null): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/?panel=field-OLD_AREA']}>
          <RegistryFieldPanel code="PUMPS" fields={[Field]} blocked={blocked} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const retireButton = (): HTMLButtonElement =>
  screen.getByRole('button', { name: '⟦registries.fieldPanel.retire⟧' });

describe('RegistryFieldPanel', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('says that the check is running while the answer is not there', () => {
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})));
    show();

    expect(screen.getByRole('status').textContent).toBe('⟦registries.fieldPanel.checking⟧');
  });

  it('shows a refusal and does not offer to retire', async () => {
    serve([{ messageKey: 'err.ECR-REG-0422.retireRead', params: { fieldCode: 'OLD_AREA', reader: 'PUMPING v4', count: '1' } }]);
    show();

    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(retireButton().disabled).toBe(true);
  });

  it('offers to retire a field that nothing blocks', async () => {
    serve([]);
    show();

    await waitFor(() => expect(retireButton().disabled).toBe(false));
  });

  it('warns about a report data set and still offers to retire', async () => {
    serve([], [{ kind: 'reportDataset', id: '7', label: 'PumpHours', route: null }]);
    show();

    expect(await screen.findByText('⟦registries.fieldPanel.reports⟧')).toBeTruthy();
    expect(retireButton().disabled).toBe(false);
  });

  it('stays unavailable while the page says why', async () => {
    serve([]);
    show('unsaved');

    await screen.findByText(/registries\.fieldPanel\.entries/);
    expect(retireButton().disabled).toBe(true);
  });
});
