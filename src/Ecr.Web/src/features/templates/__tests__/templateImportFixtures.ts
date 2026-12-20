import type { TemplateImportReport } from '../templatePackageApi';

/** A minimal package that the client accepts as a template package (the server checks the rest). */
export const PackageJson = JSON.stringify({ format: 'ecr-template-package', version: 1, template: { code: 'TPL' } });

/**
 * A plan report for tests: a registry the template needs (to create), an existing registry with needed and extra additions,
 * an identical registry, a permit type registry (under an owner), a permit type.
 */
export function planReport(overrides: Partial<TemplateImportReport> = {}): TemplateImportReport {
  return {
    dryRun: true,
    applied: false,
    outcome: 'planned',
    planHash: 'hash-1',
    packageSha256: 'sha',
    template: { code: 'TPL', mode: 'newVersionOfExisting', version: '1.0.0.1', requestedVersion: '1.0.0.0', sheets: 1, tables: 2, columns: 7, rows: 3, formulas: 1 },
    registries: [
      {
        code: 'STATUSES', status: 'missing', required: true, requiredBy: ['column S1/T1/STATUS'],
        additions: { total: 4, items: ['field:Name', 'level:L1', 'entry:ACT'] }, requiredAdditions: [], existingDifferences: [], existingDifferencesTotal: 0, reason: null,
      },
      {
        code: 'EXISTING', status: 'differs', required: true, requiredBy: ['column S1/T2/KIND', 'rule T2/R1'],
        additions: { total: 2, items: ['entry:NEW'] }, requiredAdditions: ['entry:NEW'], existingDifferences: ['entry:OLD (name)'], existingDifferencesTotal: 3, reason: null,
      },
      {
        code: 'SAME', status: 'same', required: false, requiredBy: [], additions: null, requiredAdditions: [], existingDifferences: [], existingDifferencesTotal: 0, reason: null,
      },
      {
        code: 'PRM_PT1', status: 'missing', required: false, requiredBy: [], additions: { total: 1, items: ['field:Permit_Number'] }, requiredAdditions: [],
        existingDifferences: [], existingDifferencesTotal: 0, reason: null, ownedBy: 'permitType PT1',
      },
    ],
    permitTypes: [
      {
        code: 'PT1', status: 'missing', required: false, requiredBy: [], additions: { total: 2, items: ['table:TBL', 'column:TBL.NUM'] }, requiredAdditions: [],
        existingDifferences: [], existingDifferencesTotal: 0, reason: null,
      },
    ],
    permitGroups: [
      {
        code: 'GRP', status: 'incompatible', required: true, requiredBy: ['template'], additions: null, requiredAdditions: [],
        existingDifferences: [], existingDifferencesTotal: 0,
        reason: 'permitGroupMemberUnknown: типу X немає ні в пакеті, ні в базі',
        reasons: [
          {
            code: 'permitGroupMemberUnknown', messageKey: 'templatePackage.reasonMsg.permitGroupMemberUnknown',
            params: { type: 'X' }, detail: 'permitGroupMemberUnknown: типу X немає ні в пакеті, ні в базі',
          },
          {
            code: 'permitDefinitionInvalid', messageKey: 'templatePackage.reasonMsg.permitDefinitionInvalid',
            params: { message: 'validator text', key: '' }, detail: 'permitDefinitionInvalid: validator text',
          },
        ],
      },
    ],
    blockers: [
      {
        kind: 'dependencyNotAccepted', location: 'registry STATUSES', detail: 'Без згоди на створення шаблон не імпортується',
        messageKey: 'templatePackage.msg.dependencyNotAccepted',
        params: { kind: 'registry', code: 'STATUSES', requiredBy: 'column S1/T1/STATUS' },
      },
    ],
    warnings: [
      {
        kind: 'versionRenamed', location: 'TPL', detail: 'Версія 1.0.0.0 уже є',
        messageKey: 'templatePackage.msg.versionRenamed', params: { from: '1.0.0.0', to: '1.0.0.1' },
      },
    ],
    ssrsImpact: { newColumns: ['S1/T1/NEWCOL'], removedColumns: ['S1/T1/OLDCOL'], typeFamilyChanges: [], removedTables: ['S1/T9'], wideTables: [] },
    renames: [{ kind: 'relation', from: 'REL1', to: 'REL1_v<id нової версії>' }],
    missingPermissions: [],
    publishBlockers: [],
    publishBlockersPartial: false,
    ...overrides,
  };
}

/** A report without blockers — for the choice when all needed dependencies are checked. */
export function readyReport(overrides: Partial<TemplateImportReport> = {}): TemplateImportReport {
  return planReport({ blockers: [], ...overrides });
}
