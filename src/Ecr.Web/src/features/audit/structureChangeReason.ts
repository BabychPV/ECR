import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { siteUntilText } from '@/shared/siteMoment';
import { zoneCityName } from './zoneCityName';

/**
 * The structural change reason (`StructureChange.ChangeReason`) in the interface language.
 *
 * ⛔ Collection settings changes (`IntegrationConfigAudit.Reason`) write the reason as an ENVELOPE
 * `{"k":"integrationAudit.…","p":{…}}`: at write time the reader's language is unknown, and a ready
 * Ukrainian phrase in the English interface was P3 of the live pass of the sources screen.
 *
 * ⚠ A string that is not an envelope (old records, a reason typed by a person) and an envelope with an
 * unknown key are returned as is: a raw string is more honest than a guessed translation.
 * Keys — as LITERALS, so that the guard `EndpointCoverageTests` checks each against `09-seed.sql`.
 */
export function structureChangeReasonText(raw: string): string {
  if (!raw.startsWith('{')) return raw;

  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    return raw;
  }

  if (typeof parsed !== 'object' || parsed === null) return raw;

  const { k, p } = parsed as { k?: unknown; p?: unknown };
  if (typeof k !== 'string') return raw;
  if (p !== undefined && (typeof p !== 'object' || p === null)) return raw;

  return render(k, { ...(p as Record<string, string> | undefined) }) ?? raw;
}

/**
 * ✎ debt-1109 F13 (P3 A): the site zone from the reason envelope (`p.zone`, the «Reopen» journal) — the record time
 * column is shown in it too, so that «when» and «until …» stand in the same time. No envelope or field — `null` (the reader's zone).
 */
export function structureChangeReasonZone(raw: string | null | undefined): string | null {
  if (raw === null || raw === undefined || !raw.startsWith('{')) return null;

  try {
    const parsed = JSON.parse(raw) as { p?: { zone?: unknown } | null };
    const zone = parsed.p?.zone;
    return typeof zone === 'string' && zone.length > 0 ? zone : null;
  } catch {
    return null;
  }
}

function render(key: string, params: Record<string, string>): string | null {
  switch (key) {
    case 'integrationAudit.scheduleCreated':
      return t('integrationAudit.scheduleCreated', params);
    case 'integrationAudit.scheduleChanged':
      return t('integrationAudit.scheduleChanged', params);
    case 'integrationAudit.scheduleDependencyCleared':
      return t('integrationAudit.scheduleDependencyCleared', params);
    case 'integrationAudit.scheduleDeleted':
      return t('integrationAudit.scheduleDeleted', params);
    case 'integrationAudit.fieldMapCreated':
      return t('integrationAudit.fieldMapCreated', params);
    case 'integrationAudit.fieldMapPaused':
      return t('integrationAudit.fieldMapPaused', params);
    case 'integrationAudit.fieldMapResumed':
      return t('integrationAudit.fieldMapResumed', params);
    case 'integrationAudit.fieldMapUnitAccepted':
      return t('integrationAudit.fieldMapUnitAccepted', params);
    case 'integrationAudit.fieldMapDeleted':
      return t('integrationAudit.fieldMapDeleted', params);
    case 'integrationAudit.rowWindowCreated':
      return t('integrationAudit.rowWindowCreated', params);
    case 'integrationAudit.rowWindowChanged':
      return t('integrationAudit.rowWindowChanged', params);
    case 'integrationAudit.rowWindowDeleted':
      return t('integrationAudit.rowWindowDeleted', params);
    // D-603: binding of a monthly column cell to PI
    case 'integrationAudit.cellBindingCreated':
      return t('integrationAudit.cellBindingCreated', params);
    case 'integrationAudit.cellBindingCarried':
      return t('integrationAudit.cellBindingCarried', params);
    case 'integrationAudit.cellBindingChanged':
      return t('integrationAudit.cellBindingChanged', params);
    case 'integrationAudit.cellBindingRemoved':
      return t('integrationAudit.cellBindingRemoved', params);
    case 'integrationAudit.sourceEntityCreated':
      return t('integrationAudit.sourceEntityCreated', params);
    case 'integrationAudit.sourceEntityBound':
      return t('integrationAudit.sourceEntityBound', params);
    case 'integrationAudit.sourceEntityUnbound':
      return t('integrationAudit.sourceEntityUnbound', params);
    case 'integrationAudit.eventMapCreated':
      return t('integrationAudit.eventMapCreated', params);
    case 'integrationAudit.eventMapChanged':
      return t('integrationAudit.eventMapChanged', params);
    case 'integrationAudit.eventMapDeleted':
      return t('integrationAudit.eventMapDeleted', params);
    // D-464: bulk deletion of events that vanished from PI confirmed manually (`SyncSourceEventsHandler`).
    case 'integrationAudit.sourceEventRemovalConfirmed':
      return t('integrationAudit.sourceEventRemovalConfirmed', params);
    case 'integrationAudit.registryPolicyChanged':
      return t('integrationAudit.registryPolicyChanged', params);
    // PI-FLOW-C2: the business key attribute of a collection entity (`SetSourceEntityKeyAttributeHandler`).
    case 'integrationAudit.keyAttributeChanged':
      return t('integrationAudit.keyAttributeChanged', params);
    // fx-visible-messages-en: the full event reconciliation removed a row of an event gone from the source (`SourceEventSyncJob`).
    case 'integrationAudit.sourceEventReconcileRemoved':
      return t('integrationAudit.sourceEventReconcileRemoved', params);
    // fx-source-entity-active-toggle: a collection entity disabled / enabled (`SetSourceEntityActiveHandler`).
    case 'integrationAudit.sourceEntityDeactivated':
      return t('integrationAudit.sourceEntityDeactivated', params);
    case 'integrationAudit.sourceEntityActivated':
      return t('integrationAudit.sourceEntityActivated', params);
    case 'integrationAudit.dataSourceCreated':
      return t('integrationAudit.dataSourceCreated', params);
    case 'integrationAudit.dataSourceChanged':
      return t('integrationAudit.dataSourceChanged', params);
    // FP-7: change of a reference record validity window — how many rows were recalculated (`SetEntryValidityHandler`).
    case 'registryAudit.entryValidityRescanned':
      return t('registryAudit.entryValidityRescanned', params);
    // ✎ fx-live-1214-texts AC-1: the rest of the server keys with a catalog entry — without them the journal showed the raw envelope.
    case 'integrationAudit.sourceColumnsChanged':
      return t('integrationAudit.sourceColumnsChanged', params);
    case 'integrationAudit.sourceEntityReclassified':
      return t('integrationAudit.sourceEntityReclassified', params);
    case 'registryAudit.airLimitsImport':
      return t('registryAudit.airLimitsImport', params);
    case 'registryAudit.entryMoved':
      return t('registryAudit.entryMoved', params);
    case 'registryAudit.entryPurged':
      return t('registryAudit.entryPurged', params);
    case 'registryAudit.entryRestored':
      return t('registryAudit.entryRestored', params);
    case 'registryAudit.entryRetired':
      return t('registryAudit.entryRetired', params);
    case 'registryAudit.hierarchySaved':
      return t('registryAudit.hierarchySaved', params);
    case 'registryAudit.naeAfImport':
      return t('registryAudit.naeAfImport', params);
    case 'registryAudit.naeExcelImport':
      return t('registryAudit.naeExcelImport', params);
    case 'registryAudit.naeRootCreated':
      return t('registryAudit.naeRootCreated', params);
    // ✎ 25.11 (server language, AC-2): change reasons that were previously written in Ukrainian text.
    case 'audit.reason.methodologyImported':
      return t('audit.reason.methodologyImported', params);
    case 'audit.reason.permitActivated':
      return t('audit.reason.permitActivated', params);
    case 'audit.reason.permitDraftDeleted':
      return t('audit.reason.permitDraftDeleted', params);
    case 'audit.reason.permitRenewed':
      return t('audit.reason.permitRenewed', params);
    case 'audit.reason.projectCloned':
      return t('audit.reason.projectCloned', params);
    // F187: which columns a move of a project renamed; the record itself holds ids for the system.
    case 'audit.reason.versionPath':
      return t('audit.reason.versionPath', params);
    case 'audit.reason.versionPathCut':
      return t('audit.reason.versionPathCut', params);
    // ✎ project-window (stage 5): the next year's project was created by the year transition (`ProjectSuccessorFactory`).
    case 'audit.reason.projectRolledOver':
      return t('audit.reason.projectRolledOver', params);
    // ✎ project-window (stage 7): the «archived» marker (by a person / by a job) and returning a sheet to pending.
    case 'audit.reason.projectArchived':
      return t('audit.reason.projectArchived', params);
    case 'audit.reason.projectAutoArchived':
      return t('audit.reason.projectAutoArchived', params);
    case 'audit.reason.sheetWaiverRevoked':
      return t('audit.reason.sheetWaiverRevoked', params);
    case 'audit.reason.registryCsvImported':
      return t('audit.reason.registryCsvImported', params);
    case 'audit.reason.flaringRegistryProvisioned':
      return t('audit.reason.flaringRegistryProvisioned', params);
    case 'audit.reason.flertMirrorProvisioned':
      return t('audit.reason.flertMirrorProvisioned', params);
    case 'audit.reason.flertGasOwnedByEcr':
      return t('audit.reason.flertGasOwnedByEcr', params);
    case 'audit.reason.registryRelinked':
      return t('audit.reason.registryRelinked', params);
    // F13-p213 (i5): month for a single document — an ISO deadline.
    // ✎ debt-1109 i4-P3: in SITE time (`zone` from the envelope), like the Periods tab row; old records without `zone` —
    // in the reader's zone, as before.
    case 'document.reopen.audit.reopened': {
      const until = params['until'];
      const zone = params['zone'];
      const { zone: _zone, ...rest } = params;
      // ✎ P-1124-4: the record time in the journal is now in the READER's zone, and the deadline stays in site time (it is a deadline, D-68) —
      // so the deadline carries the zone name («… 23:59 (Atyrau)»), so that two times in one row are not read as one.
      const site = until === undefined || zone === undefined || zone.length === 0 ? null : siteUntilText(until, zone);
      return t('document.reopen.audit.reopened', {
        ...rest,
        until:
          until === undefined
            ? ''
            : site === null || zone === undefined
              ? formatDateTime(until)
              : `${site} (${zoneCityName(zone)})`,
      });
    }
    case 'document.reopen.audit.closedExpired':
      return t('document.reopen.audit.closedExpired', params);
    case 'document.reopen.audit.closedReplaced':
      return t('document.reopen.audit.closedReplaced', params);
    // i4: «Close now» on the Periods tab — a person closed the exception before the deadline.
    case 'document.reopen.audit.closedManually':
      return t('document.reopen.audit.closedManually', params);
    default:
      return null;
  }
}
