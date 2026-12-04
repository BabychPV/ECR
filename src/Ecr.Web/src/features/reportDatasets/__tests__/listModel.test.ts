import { describe, expect, it } from 'vitest';
import type { ReportDatasetListItem } from '../api';
import { datasetState, datasetTitle, datasetViewName, filterDatasets } from '../listModel';

function item(patch: Partial<ReportDatasetListItem>): ReportDatasetListItem {
  return {
    id: 1,
    code: 'WaterIntake',
    name: { en: 'Water intake' },
    consumer: 'SSRS: Water report',
    isActive: true,
    hasDraft: false,
    publishedRevision: 2,
    publishedAt: '2026-12-01T10:00:00Z',
    templates: ['Land'],
    ...patch,
  };
}

describe('datasetState', () => {
  it('розрізняє опублікований, чернетку поверх опублікованого, лише чернетку і вимкнений', () => {
    expect(datasetState(item({}))).toBe('published');
    expect(datasetState(item({ hasDraft: true }))).toBe('publishedWithDraft');
    expect(datasetState(item({ publishedRevision: null, publishedAt: null, hasDraft: true }))).toBe('draftOnly');
    expect(datasetState(item({ isActive: false, hasDraft: true }))).toBe('inactive');
  });
});

describe('datasetViewName', () => {
  it('дає імʼя вʼюхи, яке читає звіт', () => {
    expect(datasetViewName(item({}))).toBe('rpt.ds_WaterIntake');
  });
});

describe('filterDatasets', () => {
  const items = [item({}), item({ id: 2, code: 'Air', name: { en: 'Emissions' }, consumer: null, templates: ['Sea', 'Land'] })];

  it('порожній пошук лишає всі', () => {
    expect(filterDatasets(items, '  ')).toHaveLength(2);
  });

  it('шукає за кодом, назвою, споживачем і шаблоном без огляду на регістр', () => {
    expect(filterDatasets(items, 'water').map((x) => x.id)).toEqual([1]);
    expect(filterDatasets(items, 'EMISS').map((x) => x.id)).toEqual([2]);
    expect(filterDatasets(items, 'ssrs').map((x) => x.id)).toEqual([1]);
    expect(filterDatasets(items, 'sea').map((x) => x.id)).toEqual([2]);
    expect(filterDatasets(items, 'land').map((x) => x.id)).toEqual([1, 2]);
    expect(filterDatasets(items, 'nothing')).toEqual([]);
  });

  it('назва набору береться з плоского словника мов; без назви — код', () => {
    expect(datasetTitle({ en: 'Water intake' }, 'WaterIntake')).toBe('Water intake');
    expect(datasetTitle({ ru: 'Забор воды' }, 'WaterIntake')).toBe('Забор воды');
    expect(datasetTitle({ en: '' }, 'WaterIntake')).toBe('WaterIntake');
    expect(datasetTitle(null, 'WaterIntake')).toBe('WaterIntake');
  });
});
