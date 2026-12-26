import { jobKindLabel } from '@/features/workflow/jobLabel';
import { t } from '@/shared/i18n';

/**
 * ✎ debt-1109 x10: the security journal «Details» showed raw JSON (`{"roleId":7,"added":["Doc.Read"]}`). A general
 * readable display without knowing each event: «key: value» pairs joined by « · », nested — via a dot in the key,
 * arrays — via a comma. Not a JSON object (string, number, corrupted text) — as is: raw is more honest than a guessed translation.
 * The exact value stays in the cell `title`.
 */
export function auditDetailsText(raw: string | null | undefined): string {
  return auditDetails(raw).text;
}

/** Event details: readable text and the technical identifiers moved out of it (`auditDetails`). */
export interface AuditDetailsView {
  readonly text: string;
  readonly technical: readonly string[];
  /** ✎ AC-3 (C-10): the same as a «name — value» list (empty if the details are not a JSON object: then only 	ext). */
  readonly pairs: readonly AuditDetailPair[];
}

export interface AuditDetailPair {
  readonly name: string;
  readonly value: string;
}

/** userName → User name, changes.newValue → Changes · new value: the field name in words, without camelCase. */
export function humanizeDetailKey(key: string): string {
  const words = key
    .split('.')
    .map((part) => part.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/[_-]+/g, ' ').trim().toLowerCase())
    .join(' · ');

  return words.length === 0 ? key : words.charAt(0).toUpperCase() + words.slice(1);
}

/** The task `jobId`: `Type-GUID32` or `Type~target~GUID32` (`QuartzJobScheduler`). */
const JobIdPattern = /^([A-Za-z]\w*)(?:-[0-9a-fA-F]{32}|~[^~]*~[0-9a-fA-F]{32})$/;

/** The columns a move of a document warned about (`DocumentVersionMigrated`): the name of the field does not say what is wrong with them. */
const TypedNotRecognised = 'typedNotRecognised';

/** An opaque identifier: GUID (with or without dashes). */
const OpaqueIdPattern = /^(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$/;

/**
 * ✎ P-1124-4: «Details» without raw identifiers in the main text. The live screen showed
 * «jobId: IConsistencyCheckJob-9e3d… · reason: oji» — a person reads the task name, not a class name with a GUID.
 *
 * ⚠ Top level: the task `jobId` → «job: <task kind in the interface language>» (`jobKindLabel`); GUID values (`…Id`,
 * `correlationId`) are removed from the text. Both identifiers are not lost — they are in `technical` (the second,
 * muted line of the cell) and in `title` (the full JSON). The rest — as `auditDetailsText` before.
 */
export function auditDetails(raw: string | null | undefined): AuditDetailsView {
  if (raw === null || raw === undefined || raw.trim() === '') return { text: '—', technical: [], pairs: [] };

  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    return { text: raw, technical: [], pairs: [] };
  }

  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return { text: raw, technical: [], pairs: [] };

  const technical: string[] = [];
  const readable: Record<string, unknown> = {};

  for (const [key, value] of Object.entries(parsed as Record<string, unknown>)) {
    if (typeof value === 'string') {
      const job = JobIdPattern.exec(value);
      if (job !== null && /id$/i.test(key)) {
        readable[key.replace(/Id$/i, '')] = jobKindLabel(job[1]!);
        technical.push(value);
        continue;
      }

      if (OpaqueIdPattern.test(value)) {
        technical.push(value);
        continue;
      }
    }

    readable[key] = value;
  }

  const parts: AuditDetailPair[] = [];
  flatten(readable, '', parts);
  return {
    text: parts.length === 0 ? '—' : parts.map((part) => `${part.name}: ${part.value}`).join(' · '),
    technical,
    pairs: parts
      // F183: a move that puts no typed number at risk says nothing about it.
      .filter((part) => part.name !== TypedNotRecognised || part.value !== '—')
      .map((part) => ({
        name: part.name === TypedNotRecognised ? t('documents.migrateKindTypedNotRecognised') : humanizeDetailKey(part.name),
        value: part.value,
      })),
  };
}

function flatten(value: Record<string, unknown>, prefix: string, parts: AuditDetailPair[]): void {
  for (const [key, item] of Object.entries(value)) {
    const name = prefix === '' ? key : `${prefix}.${key}`;
    if (item !== null && typeof item === 'object' && !Array.isArray(item)) {
      flatten(item as Record<string, unknown>, name, parts);
    } else {
      parts.push({ name, value: scalar(item) });
    }
  }
}

/**
 * ✎ debt-1110: an array of OBJECTS (the `RegistryValueChanged` event: `changes: [{field, oldValue, newValue}, …]`) gave raw
 * JSON for each element. Now any depth gets the same readable form: an object in an array — `(key: value, …)`,
 * such elements are joined by «; », simple values — as before by a comma.
 */
function scalar(item: unknown): string {
  if (item === null || item === undefined) return '—';
  if (Array.isArray(item)) {
    if (item.length === 0) return '—';
    const hasObjects = item.some((x) => x !== null && typeof x === 'object');
    return item.map((x) => scalar(x)).join(hasObjects ? '; ' : ', ');
  }
  if (typeof item === 'object') {
    const entries = Object.entries(item as Record<string, unknown>);
    return entries.length === 0 ? '—' : `(${entries.map(([key, value]) => `${key}: ${scalar(value)}`).join(', ')})`;
  }
  return String(item);
}
