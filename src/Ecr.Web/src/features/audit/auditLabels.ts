import { hasText, t } from '@/shared/i18n';

/**
 * Audit journal labels (RC19, «language on the Audit page»): the operation, entity and security event type
 * come from the server as raw identifiers (`Update`, `cfg.RegistryDef`, `JobRestarted`), and in the
 * ru/kz interface they stood in English in the middle of a translated string.
 *
 * ⚠ Keys — `audit.operationLabel.*`, `audit.entityLabel.*`, `audit.eventLabel.*`. An unknown value
 * (a new event not yet added to the catalog) is neither hidden nor guessed: a readable form of the
 * identifier itself is shown (`SaveCollectionSchedule` → «Save collection schedule»), and the exact value
 * stays in the cell `title` — the journal is evidence, and the raw code must be available.
 */

/** `SaveCollectionSchedule` → `Save collection schedule`; the schema and dots (`cfg.TableDef`) are split into words. */
export function humanizeIdentifier(raw: string): string {
  const words = raw
    .replace(/^[a-z]+\./, '')
    .replace(/[._]+/g, ' ')
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .trim();

  if (words === '') return raw;

  return words.charAt(0).toUpperCase() + words.slice(1).toLowerCase();
}

export function operationLabel(operation: string): string {
  const key = `audit.operationLabel.${operation}`;

  return hasText(key) ? t(key) : humanizeIdentifier(operation);
}

export function entityTypeLabel(entityType: string): string {
  const key = `audit.entityLabel.${entityType}`;

  return hasText(key) ? t(key) : humanizeIdentifier(entityType);
}

export function securityEventLabel(eventType: string): string {
  const key = `audit.eventLabel.${eventType}`;

  return hasText(key) ? t(key) : humanizeIdentifier(eventType);
}
