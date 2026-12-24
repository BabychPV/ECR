import { afterEach, describe, expect, it, vi, beforeEach } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CalculationResultsPanel, changedRegistriesOf, registryDisplayName } from '@/features/methodologies/CalculationResultsPanel';
import type { CalculationResultDto } from '@/api/types';
import { testTheme } from '@/test/render';

/**
 * Staleness banner due to a registry edit (RT-25, FEATURE-REGISTRY-TABLES §5.10 item 2).
 *
 * ⛔ The cause of staleness is not only input: the methodology reads a registry, and an edit of the registry after
 * the run makes the numbers invalid just the same. Without the registry name a person would look for a change in the document.
 */

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function registry(code: string, en: string): unknown {
  return { id: code.length, code, fields: [], isHierarchical: false, isTemporal: false, nameL10n: { values: { en } }, sourceKind: 'Local' };
}

/** `registries` — the catalogue response; `'forbidden'` — 403 (no `Registry.View`); `ofFormulas` — the changed registries of a month without numbers. */
function mockServer(results: unknown[], registries: unknown[] | 'forbidden' = [], ofFormulas: string[] = []): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path.endsWith('/api/v1/units')) return json([{ id: 8, code: 't', nameL10n: { values: {} } }]);
      if (path.endsWith('/calculation-results')) return json(results);
      if (path.endsWith('/calculation-results/changed-registries')) return json(ofFormulas);
      if (path.endsWith('/api/v1/registries')) {
        return registries === 'forbidden'
          ? new Response(JSON.stringify({ status: 403, errorCode: 'ECR-AUTH-0403' }), {
              status: 403,
              headers: { 'Content-Type': 'application/problem+json' },
            })
          : json(registries);
      }

      return json(null);
    }),
  );
}

function row(outputCode: string, changedRegistries: string[] | null, isStale = changedRegistries !== null): CalculationResultDto {
  return {
    sourceRowKey: 'R1',
    outputCode,
    value: '20',
    unitId: 8,
    substanceEntryId: null,
    methodologyVersionId: 5,
    methodologyCode: 'HSE301',
    methodologyVersion: '1.0.0',
    isStale,
    calculatedAt: '2026-09-30T10:00:00Z',
    inputsChangedAt: isStale ? '2026-09-30T11:00:00Z' : null,
    changedRegistries,
  };
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <CalculationResultsPanel documentId={19} periodKey={202609} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

// ✎ ui-sheet-bottom: the block is collapsed by default — these tests check the CONTENT, so they expand it as a person would.
beforeEach(() => {
  window.localStorage.setItem('ecr.calcResults.collapsed', '0');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('CalculationResultsPanel: довідник змінено після розрахунку (RT-25)', () => {
  /** Mutation: remove the `data-results-stale-registry` rows — the banner is silent about which registry is to blame. */
  it('банер називає кожен змінений довідник рівно раз, хоч рядків чисел кілька', async () => {
    mockServer([row('CO2', ['GAS_COMPOSITION', 'COMPONENT']), row('CH4', ['GAS_COMPOSITION', 'COMPONENT'])]);
    show();

    await waitFor(() => expect(document.querySelectorAll('[data-results-stale-registry]')).toHaveLength(2));
    const names = [...document.querySelectorAll('[data-results-stale-registry]')].map((node) =>
      node.getAttribute('data-results-stale-registry'),
    );
    expect(names).toEqual(['COMPONENT', 'GAS_COMPOSITION']);
    expect(document.querySelector('[data-results-stale-registry="COMPONENT"]')?.textContent).toContain(
      'calculation.staleRegistry',
    );
  });

  /** Mutation: the banner condition is only `isStale` — the registry changed, yet the numbers are shown as valid. */
  it('змінений довідник показує банер, навіть коли сервер не підняв isStale', async () => {
    mockServer([row('CO2', ['COMPONENT'], false)]);
    show();

    await waitFor(() => expect(document.querySelector('[data-results-stale]')).not.toBeNull());
  });

  it('застаріле введенням без довідників — банер без рядків довідника', async () => {
    mockServer([row('CO2', [], true)]);
    show();

    await waitFor(() => expect(document.querySelector('[data-results-stale]')).not.toBeNull());
    expect(document.querySelector('[data-results-stale-registry]')).toBeNull();
  });

  /** Mutation: `code` goes into the banner instead of `registryDisplayName` — the person sees a code, not a name. */
  it('банер називає довідник назвою з каталогу, а не кодом', async () => {
    mockServer([row('CO2', ['GAS_COMPOSITION'])], [registry('GAS_COMPOSITION', 'Gas composition')]);
    show();

    await waitFor(() =>
      expect(document.querySelector('[data-results-stale-registry="GAS_COMPOSITION"]')?.textContent).toContain(
        'name=Gas composition',
      ),
    );
  });

  it('без права на каталог банер показує код і не ламає панель', async () => {
    mockServer([row('CO2', ['GAS_COMPOSITION'])], 'forbidden');
    show();

    await waitFor(() =>
      expect(document.querySelector('[data-results-stale-registry="GAS_COMPOSITION"]')?.textContent).toContain(
        'name=GAS_COMPOSITION',
      ),
    );
    expect(document.querySelector('[data-results-stale]')).not.toBeNull();
  });

  /** Mutation: the note is drawn only next to numbers — a document calculated by template formulas is marked with no reason given. */
  it('no methodology numbers: the registry read by the template formulas is named above the empty state', async () => {
    mockServer([], [registry('COMPONENT', 'Component')], ['COMPONENT']);
    show();

    await waitFor(() =>
      expect(document.querySelector('[data-results-stale-registry="COMPONENT"]')?.textContent).toContain('name=Component'),
    );
    expect(document.body.textContent).toContain('documents.noCalculationResults');
  });

  /** Mutation: ask always — a second reading of the staleness for every opened panel. */
  it('with numbers the registries come with them: no second request', async () => {
    mockServer([row('CO2', ['COMPONENT'])], [], ['OTHER']);
    show();

    await waitFor(() => expect(document.querySelector('[data-results-stale-registry="COMPONENT"]')).not.toBeNull());
    const calls = (fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls;
    expect(calls.some(([input]) => String(input).includes('changed-registries'))).toBe(false);
    expect(document.querySelector('[data-results-stale-registry="OTHER"]')).toBeNull();
  });

  it('назва: каталог → назва; немає в каталозі чи порожня назва → код', () => {
    const list = [registry('A', 'Alpha'), registry('B', '')] as Parameters<typeof registryDisplayName>[1];

    expect(registryDisplayName('A', list)).toBe('Alpha');
    expect(registryDisplayName('B', list)).toBe('B');
    expect(registryDisplayName('C', list)).toBe('C');
    expect(registryDisplayName('A', undefined)).toBe('A');
  });

  it('без змінених довідників каталог не запитується', async () => {
    mockServer([row('CO2', [], true)]);
    show();

    await waitFor(() => expect(document.querySelector('[data-results-stale]')).not.toBeNull());
    const calls = (fetch as unknown as { mock: { calls: unknown[][] } }).mock.calls;
    expect(calls.some(([input]) => String(input).split('?')[0]?.endsWith('/api/v1/registries'))).toBe(false);
  });

  it('старий сервер без поля — нічого не ламається', () => {
    const legacy = { ...row('CO2', null, false) } as Partial<CalculationResultDto>;
    delete legacy.changedRegistries;

    expect(changedRegistriesOf([legacy as CalculationResultDto])).toEqual([]);
  });
});
