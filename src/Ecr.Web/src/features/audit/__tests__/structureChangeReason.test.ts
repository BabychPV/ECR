import { describe, it, expect } from 'vitest';
import { structureChangeReasonText } from '@/features/audit/structureChangeReason';

/**
 * P3 of the live pass of the sources screen: the collection settings change reason in the
 * structure changes journal was a Ukrainian server phrase in any interface.
 * Now the server writes the `integrationAudit.*` envelope, and the client expands it with a catalog key.
 *
 * ⚠ The catalog is not loaded in tests — `t` returns the key itself; therefore the proof is
 * «the catalog key is shown, not raw JSON and not Ukrainian».
 */
describe('structureChangeReasonText', () => {
  it('конверт integrationAudit.* — ключ каталогу, не сирий JSON', () => {
    const raw = '{"k":"integrationAudit.sourceEntityCreated","p":{"entity":"FLD-1","connection":"PI-MAIN"}}';

    const shown = structureChangeReasonText(raw);

    expect(shown).toContain('integrationAudit.sourceEntityCreated');
    expect(shown).not.toContain('{"k"');
  });

  it.each([
    'integrationAudit.scheduleCreated',
    'integrationAudit.scheduleChanged',
    'integrationAudit.scheduleDeleted',
    'integrationAudit.scheduleDependencyCleared',
    'integrationAudit.fieldMapCreated',
    'integrationAudit.fieldMapPaused',
    'integrationAudit.fieldMapResumed',
    'integrationAudit.fieldMapUnitAccepted',
    'integrationAudit.fieldMapDeleted',
    'integrationAudit.rowWindowCreated',
    'integrationAudit.rowWindowChanged',
    'integrationAudit.rowWindowDeleted',
    // D-603: binding of a cell to PI
    'integrationAudit.cellBindingCreated',
    'integrationAudit.cellBindingCarried',
    'integrationAudit.cellBindingChanged',
    'integrationAudit.cellBindingRemoved',
    'integrationAudit.sourceEntityCreated',
    'integrationAudit.sourceEntityBound',
    'integrationAudit.sourceEntityUnbound',
    'integrationAudit.eventMapCreated',
    'integrationAudit.eventMapChanged',
    'integrationAudit.eventMapDeleted',
    'integrationAudit.registryPolicyChanged',
    'integrationAudit.keyAttributeChanged',
    // fx-source-entity-active-toggle
    'integrationAudit.sourceEntityDeactivated',
    'integrationAudit.sourceEntityActivated',
    'integrationAudit.dataSourceCreated',
    'integrationAudit.dataSourceChanged',
    // FP-7: «Rows recalculated» is no longer a ready Ukrainian phrase in the English interface.
    'registryAudit.entryValidityRescanned',
    // ✎ 25.11 (server language, AC-2)
    'audit.reason.methodologyImported',
    'audit.reason.permitActivated',
    'audit.reason.permitDraftDeleted',
    'audit.reason.permitRenewed',
    'audit.reason.projectCloned',
    // F187
    'audit.reason.versionPath',
    'audit.reason.versionPathCut',
    'audit.reason.projectRolledOver',
    'audit.reason.projectArchived',
    'audit.reason.projectAutoArchived',
    'audit.reason.sheetWaiverRevoked',
    'audit.reason.registryCsvImported',
    'audit.reason.flaringRegistryProvisioned',
    'audit.reason.flertMirrorProvisioned',
    'audit.reason.flertGasOwnedByEcr',
    'audit.reason.registryRelinked',
    // ✎ fx-live-1214-texts AC-1: keys that were not in the deployment (the journal showed raw JSON)
    'integrationAudit.sourceColumnsChanged',
    'integrationAudit.sourceEntityReclassified',
    'registryAudit.airLimitsImport',
    'registryAudit.entryMoved',
    'registryAudit.entryPurged',
    'registryAudit.entryRestored',
    'registryAudit.entryRetired',
    'registryAudit.hierarchySaved',
    'registryAudit.naeAfImport',
    'registryAudit.naeExcelImport',
    'registryAudit.naeRootCreated',
  ])('%s — відомий ключ розгортається', (key) => {
    const raw = JSON.stringify({ k: key, p: { id: '1' } });

    expect(structureChangeReasonText(raw)).not.toBe(raw);
  });

  it('старий запис (готова фраза) і причина людини — як є', () => {
    expect(structureChangeReasonText('Сутність збору «FLD-1» заведено.')).toBe('Сутність збору «FLD-1» заведено.');
    expect(structureChangeReasonText('Typo fix')).toBe('Typo fix');
  });

  it('невідомий ключ і зламаний JSON — сирий рядок, а не вгаданий переклад', () => {
    expect(structureChangeReasonText('{"k":"other.key"}')).toBe('{"k":"other.key"}');
    expect(structureChangeReasonText('{not json')).toBe('{not json');
    expect(structureChangeReasonText('{"p":{}}')).toBe('{"p":{}}');
  });
});
