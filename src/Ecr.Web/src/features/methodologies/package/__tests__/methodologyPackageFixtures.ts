import type { MethodologyDto } from '@/api/types';
import type { MethodologyImportItem, MethodologyImportReport } from '../methodologyPackageApi';

/** A version of the methodology list (only the fields the dialog reads). */
function version(id: number, versionNumber: string, engine: 'Script' | 'Formulas', effectiveFrom: string | null): unknown {
  return {
    id,
    versionNumber,
    engine,
    level: 'Configuration',
    status: 'Published',
    effectiveFrom,
    numericMode: 'Strict',
    calendarMode: 'Actual',
    traceLevel: 'ErrorsOnly',
  };
}

/** The list: two script methodologies (one with two versions), a library and a formula one without a script version. */
export const Methodologies = [
  {
    id: 1,
    code: 'FLARE',
    nameL10n: { values: { en: 'Flare gas' } },
    versions: [version(10, '1.0', 'Script', '2020-01-01'), version(11, '2.0', 'Script', '2021-01-01')],
  },
  { id: 2, code: 'BOILER', nameL10n: { values: { en: 'Boilers' } }, versions: [version(20, '1.0', 'Script', '2020-01-01')] },
  { id: 3, code: 'LIB_COMMON', nameL10n: { values: { en: 'Common library' } }, versions: [version(30, '1.0', 'Script', '2020-01-01')] },
  { id: 4, code: 'OLD_FORMULA', nameL10n: { values: { en: 'Old formulas' } }, versions: [version(40, '1.0', 'Formulas', '2020-01-01')] },
] as unknown as MethodologyDto[];

/** The package file text that passes the client check. */
export const PackageJson = JSON.stringify({
  format: 'ecr-methodology-package',
  version: 2,
  exportedAt: '2026-12-08T10:00:00Z',
  productVersion: '1.0',
  methodologies: [{ code: 'FLARE' }, { code: 'BOILER' }, { code: 'SAME' }, { code: 'BROKEN' }],
});

function item(code: string, action: string, patch: Partial<MethodologyImportItem> = {}): MethodologyImportItem {
  return {
    code,
    name: { en: `${code} name` },
    kind: 'DataDriven',
    action,
    selected: false,
    version: action === 'blocked' ? null : '1.0',
    requestedVersion: null,
    sourceStatus: 'Published',
    tests: 0,
    scriptLines: 12,
    methodologyId: null,
    versionId: null,
    blockers: [],
    warnings: [],
    ...patch,
  } as MethodologyImportItem;
}

/** The plan report: a new methodology, a new version with renumbering, an already existing and a blocked one. */
export function planReport(planHash = 'hash-1'): MethodologyImportReport {
  return {
    dryRun: true,
    applied: false,
    outcome: 'ready',
    planHash,
    packageSha256: 'sha',
    items: [
      item('FLARE', 'createMethodology', { tests: 3 }),
      item('BOILER', 'addVersion', {
        version: '1.1',
        requestedVersion: '1.0',
        methodologyId: 2,
        warnings: [{ code: 'versionRenumbered', params: { requested: '1.0', version: '1.1' }, detail: 'renumbered' }],
      }),
      item('SAME', 'unchanged', { methodologyId: 5, versionId: 50 }),
      item('BROKEN', 'blocked', {
        blockers: [{ code: 'scriptHashMismatch', params: {}, detail: 'hash' }],
      }),
    ],
    blockers: [],
    totals: { methodologiesToCreate: 1, versionsToCreate: 2, unchanged: 1, blocked: 1, warnings: 1 },
  } as MethodologyImportReport;
}

/** The report of writing the selected ones. */
export function appliedReport(codes: readonly string[]): MethodologyImportReport {
  const plan = planReport();

  return {
    ...plan,
    dryRun: false,
    applied: true,
    outcome: 'imported',
    items: plan.items.map((entry, index) =>
      codes.includes(entry.code) ? { ...entry, selected: true, methodologyId: 100 + index, versionId: 200 + index } : entry,
    ),
    totals: { ...plan.totals, versionsToCreate: codes.length },
  } as MethodologyImportReport;
}
