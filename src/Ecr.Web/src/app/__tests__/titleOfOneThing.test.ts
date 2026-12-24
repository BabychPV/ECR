import { describe, expect, it } from 'vitest';
import { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { buildCrumbChain, type CrumbMatch } from '@/app/Breadcrumbs';
import { routes } from '@/app/routes';
import { formatDocumentTitle } from '@/app/useRouteTransitionFocus';

/**
 * fx-tab-title: pages that open ONE thing by `:id` / `:code` name it in the tab and in the breadcrumb, from the cache of the
 * query the page runs anyway. One test per kind of page (not per page): permit, permit type, methodology, report dataset.
 * Nothing is shown while the cache is empty (the static page title stays, never a raw id).
 */
const client = () => new QueryClient({ defaultOptions: { queries: { retry: false } } });

function titleAndCrumbs(
  qc: QueryClient,
  route: { path: string; handle: CrumbMatch['handle'] },
  pathname: string,
  params: Record<string, string>,
): { title: string; texts: (string | null)[] } {
  const chain = buildCrumbChain([{ pathname, params, handle: route.handle }], qc);
  return { title: formatDocumentTitle(chain), texts: chain.map((entry) => entry.text) };
}

describe('fx-tab-title: a page of one permit', () => {
  it('permit page: the tab and the last crumb carry the number; the import page names the permit in its parent crumb', () => {
    const qc = client();
    qc.setQueryData(['permits', 'item', 7], { id: 7, number: 'NA-2026-77' });

    const detail = titleAndCrumbs(qc, routes.adminPermit, '/admin/permits/7', { id: '7' });
    expect(detail.title.startsWith('NA-2026-77 · ')).toBe(true);
    expect(detail.texts.at(-1)).toBe('NA-2026-77');

    const imported = titleAndCrumbs(qc, routes.adminPermitImport, '/admin/permits/7/import', { id: '7' });
    expect(imported.texts).toContain('NA-2026-77');
  });

  it('permit not loaded: no number, no raw id', () => {
    const { title, texts } = titleAndCrumbs(client(), routes.adminPermit, '/admin/permits/7', { id: '7' });
    expect(texts.join('|')).not.toContain('NA-');
    expect(title).not.toMatch(/\b7\b/);
  });
});

describe('fx-tab-title: a page of one permit type', () => {
  it('names the type; not loaded - the static title', () => {
    const qc = client();
    qc.setQueryData(['permits', 'types', 'AIR'], { code: 'AIR', nameL10n: { en: 'Air emission permit' } });
    const named = titleAndCrumbs(qc, routes.adminPermitTypeEditor, '/admin/permits/types/AIR', { code: 'AIR' });
    expect(named.title.startsWith('Air emission permit · ')).toBe(true);

    const cold = titleAndCrumbs(client(), routes.adminPermitTypeEditor, '/admin/permits/types/AIR', { code: 'AIR' });
    expect(cold.title).not.toContain('Air emission permit');
    expect(cold.title).not.toContain('AIR');
  });
});

describe('fx-tab-title: pages of one methodology', () => {
  const methodology = { id: 3, code: 'ECW_C11', group: null, nameL10n: { values: { en: 'Stationary combustion' } }, versions: [] };

  it('versions page and script page name the methodology (the script page in its parent crumb)', () => {
    const qc = client();
    qc.setQueryData(queryKeys.methodologies.list(), [methodology]);

    const versions = titleAndCrumbs(qc, routes.adminMethodologyVersions, '/admin/methodologies/3/versions', { id: '3' });
    expect(versions.title.startsWith('Stationary combustion · ')).toBe(true);

    const script = titleAndCrumbs(qc, routes.adminMethodologyScript, '/admin/methodologies/3/versions/9/script', { id: '3', vid: '9' });
    expect(script.texts).toContain('Stationary combustion');
  });

  it('list not loaded: no name', () => {
    const versions = titleAndCrumbs(client(), routes.adminMethodologyVersions, '/admin/methodologies/3/versions', { id: '3' });
    expect(versions.title).not.toContain('Stationary combustion');
    expect(versions.title).not.toMatch(/\b3\b/);
  });
});

describe('fx-tab-title: a page of one report dataset', () => {
  it('names the dataset by its name, else its code; not loaded - the static title', () => {
    const qc = client();
    qc.setQueryData(queryKeys.reportDatasets.editor(5), { datasetId: 5, spec: { code: 'RDS_FLARE', name: { en: 'Flaring report' } } });
    const named = titleAndCrumbs(qc, routes.adminReportDataset, '/admin/report-datasets/5', { id: '5' });
    expect(named.title.startsWith('Flaring report · ')).toBe(true);

    const cold = titleAndCrumbs(client(), routes.adminReportDataset, '/admin/report-datasets/5', { id: '5' });
    expect(cold.title).not.toContain('Flaring report');
    expect(cold.title).not.toContain('RDS_FLARE');
  });
});
