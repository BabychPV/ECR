import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { TestProviders } from '@/test/render';
import { apiFetch } from '@/api/client';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import type { DatasetSpec } from '../draftModel';
import { sourceSchemaQuery } from '../api';
import { sourceTitle } from '../MappingMatrix';
import { SourcesPanel } from '../SourcesPanel';

/** F399: a source that starts from a permit, a registry or the gas composition says what it starts from. The texts are real, from the seeds. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));

vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(() => Promise.resolve({ viewName: '', exists: true, columns: [] })),
}));

afterEach(cleanup);

const source = {
  label: '', templateCode: '', sheetCode: '', tableCode: '', fromYearMonth: null, toYearMonth: null,
  templateVersions: null, succeeds: null, rowFilter: null, map: {},
};

const spec: DatasetSpec = {
  schema: 1,
  code: 'Ds',
  name: { en: 'Ds' },
  description: null,
  consumer: null,
  columns: [],
  sources: [
    { ...source, shape: 'Permit', base: { permitType: 'TYPE_A' } },
    { ...source, shape: 'PermitTable', base: { permitType: 'TYPE_A', table: 'LIMITS' } },
    { ...source, shape: 'Registry', base: { registry: 'PLACES' } },
    { ...source, shape: 'GasComposition', base: { gasLevel: 'Component' } },
  ],
};

const titles = ['1. Permit: TYPE_A', '2. Table of a permit: TYPE_A / LIMITS', '3. Registry: PLACES', '4. Gas composition: component'];

describe('a source of a new base', () => {
  it('has the same name wherever the sources are named', () => {
    expect(spec.sources.map((_, index) => sourceTitle(spec, index + 1))).toEqual(titles);

    // The label of the author still comes first.
    const labelled = { ...spec, sources: spec.sources.map((s) => ({ ...s, label: 'Mine' })) };
    expect(sourceTitle(labelled, 1)).toBe('1. Mine');
  });

  it('asks for the columns of the view it starts from, and for none while that is not known', async () => {
    const asked: string[] = [];
    for (const one of [...spec.sources, { ...source, shape: 'Permit' as const, base: {} }, { ...source, shape: 'PermitTable' as const, base: { permitType: 'TYPE_A' } },
      { ...source, shape: 'GasComposition' as const, base: {} }]) {
      const query = sourceSchemaQuery(one);
      if (query.enabled) {
        await query.queryFn();
        asked.push(String(vi.mocked(apiFetch).mock.lastCall?.[0]).replace('/api/v1/report-datasets/', ''));
      }
    }

    expect(asked).toEqual([
      'join-columns?code=TYPE_A&kind=PermitHeader',
      'join-columns?code=TYPE_A&kind=PermitTable&table=LIMITS',
      'join-columns?code=PLACES&kind=Registry',
      'source-columns?shape=GasComposition&gasLevel=Component',
    ]);
  });

  it('is not shown as rows of a table in the list of sources', () => {
    render(
      <TestProviders>
        <SourcesPanel datasetId={1} spec={spec} schemas={[]} canCheckJoins={false} readOnly onChange={vi.fn()} />
      </TestProviders>,
    );

    const list = document.querySelector('[data-dataset-sources]');
    for (const title of titles) {
      expect(list?.textContent).toContain(title);
    }

    expect(screen.queryByText(Catalog['reportDatasets.shape.wide'] ?? 'missing')).toBeNull();
    expect(screen.getByText('Gas composition')).toBeTruthy();
  });
});
