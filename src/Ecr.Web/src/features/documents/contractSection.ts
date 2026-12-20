import type { components } from '@/api/schema';
import { localized } from '@/shared/i18n/localized';

type DocumentHeaderField = components['schemas']['DocumentHeaderFieldDto'];

/**
 * The "Contract" section of the document header — field order as in the Excel form
 * (Contract-tab discrepancy report, RC15-A).
 *
 * ⛔ Header field definitions are introduced by the template version (server side), so a field
 * is recognised by the normalized CODE or the English label (`Area`, `Filled in by`…):
 * unrecognised fields go after the section as a plain list and nothing is lost.
 */
export const ContractOrder = [
  { key: 'area', names: ['area'] },
  { key: 'contractor', names: ['contractor'] },
  { key: 'region', names: ['region'] },
  { key: 'location', names: ['location', 'facility', 'locationfacility'] },
  { key: 'onshoreOffshore', names: ['onoffshore', 'onshoreoffshore', 'onshore', 'offshore'] },
  { key: 'filledInBy', names: ['filledinby', 'filledby'] },
  { key: 'contractHolder', names: ['contractholder'] },
  { key: 'contractNumber', names: ['contractnumber', 'contractno'] },
  { key: 'activityType', names: ['typeofactivity', 'activitytype'] },
  { key: 'processedOn', names: ['processedon'] },
  // File Number is the document's BusinessKey, not a header field: shown read-only.
  { key: 'fileNumber', names: ['filenumber', 'businesskey'] },
  { key: 'permitNumber', names: ['permitnumber', 'permit'] },
  // ✎ B74 P4 (D-576): the document template (code) is a service row, like File Number and Version.
  { key: 'template', names: ['template', 'templatecode'] },
  { key: 'version', names: ['version'] },
] as const;

export type ContractKey = (typeof ContractOrder)[number]['key'];

/** Fields the user does not edit: File Number (BusinessKey) and Version. */
const ReadOnlyKeys: ReadonlySet<ContractKey> = new Set<ContractKey>(['fileNumber', 'template', 'version']);

const normalize = (text: string): string => text.toLowerCase().replace(/[^\p{L}\p{N}]/gu, '');

/** Section key for a header field, or `null` — the field is not from "Contract". */
export function contractKeyOf(field: DocumentHeaderField): ContractKey | null {
  const candidates = [normalize(field.code), normalize(field.label.values?.en ?? '')];

  for (const entry of ContractOrder) {
    if (candidates.some((candidate) => (entry.names as readonly string[]).includes(candidate))) return entry.key;
  }

  return null;
}

export function isContractReadOnly(key: ContractKey | null): boolean {
  return key !== null && ReadOnlyKeys.has(key);
}

/** Label "EN — RU"; if one of the languages is missing or they coincide — the plain localized one. */
export function bilingualLabel(field: DocumentHeaderField): string {
  const en = field.label.values?.en?.trim() ?? '';
  const ru = field.label.values?.ru?.trim() ?? '';

  return en.length > 0 && ru.length > 0 && en !== ru ? `${en} — ${ru}` : localized(field.label);
}

/** Section fields in Excel order and the rest (in response order). A duplicate key goes to the "rest". */
export function splitContractFields(fields: readonly DocumentHeaderField[]): {
  readonly contract: readonly (readonly [ContractKey, DocumentHeaderField])[];
  readonly other: readonly DocumentHeaderField[];
} {
  const byKey = new Map<ContractKey, DocumentHeaderField>();
  const other: DocumentHeaderField[] = [];

  for (const field of fields) {
    const key = contractKeyOf(field);

    if (key === null || byKey.has(key)) other.push(field);
    else byKey.set(key, field);
  }

  const contract = ContractOrder.flatMap((entry): [ContractKey, DocumentHeaderField][] => {
    const field = byKey.get(entry.key);

    return field === undefined ? [] : [[entry.key, field]];
  });

  return { contract, other };
}
