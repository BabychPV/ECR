import type { CreatePermitRequest, PermitTypeListItem } from '../api/types';
import { furtherBody, type FurtherField, type FurtherValues } from '../permit/furtherModel';

/**
 * Pure model of the «New permit» wizard (PM-07; mockup `new-permit`): step data, initial dates, «Details» step
 * check, request body. Nothing from React: everything is verifiable without a render.
 *
 * ⛔ Only what the server would also reject is checked (`numberRequired`, `validityOrder`): the client shows
 * the refusal BEFORE the click, but does not invent its own rules (length, number format, location being required).
 */
export interface NewPermitData {
  /** Code of the chosen type or empty. */
  readonly type: string;
  readonly number: string;
  readonly location: string;
  /** `YYYY-MM-DD`: first valid day. */
  readonly validFrom: string;
  /** `YYYY-MM-DD`: first NOT valid day. */
  readonly validTo: string;
  /** Values of the required header fields without a role, by code. */
  readonly fields: FurtherValues;
}

export type NewPermitProblem = 'typeRequired' | 'numberRequired' | 'datesRequired' | 'validityOrder';

const Iso = /^\d{4}-\d{2}-\d{2}$/;

function pad(value: number): string {
  return String(value).padStart(2, '0');
}

/** `YYYY-MM-DD` from LOCAL date components (not UTC: the person enters their own calendar day). */
export function isoDate(date: Date): string {
  return `${String(date.getFullYear())}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** Initial validity: from today for exactly a year (same as the default renewal on the server). */
export function defaultValidity(today: Date): { validFrom: string; validTo: string } {
  const next = new Date(today.getFullYear() + 1, today.getMonth(), today.getDate());

  return { validFrom: isoDate(today), validTo: isoDate(next) };
}

/**
 * Last VALID day to show the person («Dec 5, 2027»), if `validTo` is the first NOT valid day (B-10).
 * Returns the input if it is not `YYYY-MM-DD`.
 */
export function lastValidDay(validTo: string): string {
  if (!Iso.test(validTo)) return validTo;
  const [year, month, day] = validTo.split('-').map(Number) as [number, number, number];

  return isoDate(new Date(year, month - 1, day - 1));
}

/**
 * ⛔ The type is NOT preselected (PA-U-08): «Next» without a choice created a permit of the wrong type. An empty `type`
 * stops the first step (`checkType` → `typeRequired`) until the person chooses explicitly.
 */
export function initialData(today: Date): NewPermitData {
  return { type: '', number: '', location: '', ...defaultValidity(today), fields: {} };
}

/** Types for which permits can be created: only published (`status === 'Published'`). */
export function publishedTypes(types: readonly PermitTypeListItem[]): PermitTypeListItem[] {
  return types.filter((item) => item.status === 'Published');
}

/** «Type» step check. */
export function checkType(data: NewPermitData, types: readonly PermitTypeListItem[]): NewPermitProblem | null {
  return publishedTypes(types).some((item) => item.code === data.type) ? null : 'typeRequired';
}

/** «Details» step check: number, both dates, end after start. */
export function checkDetails(data: NewPermitData): NewPermitProblem | null {
  if (data.number.trim().length === 0) return 'numberRequired';
  if (!Iso.test(data.validFrom) || !Iso.test(data.validTo)) return 'datesRequired';
  if (data.validTo <= data.validFrom) return 'validityOrder';

  return null;
}

/** Body of `POST /api/v1/permits`: empty location — `null`, not an empty string; `asked` — the further fields the wizard shows. */
export function toRequest(data: NewPermitData, asked: readonly FurtherField[] = []): CreatePermitRequest {
  const location = data.location.trim();

  return {
    typeCode: data.type,
    number: data.number.trim(),
    location: location.length === 0 ? null : location,
    issueDate: null,
    validFrom: data.validFrom,
    validTo: data.validTo,
    reportingFlags: null,
    ...(asked.length > 0 ? { fields: furtherBody(asked, data.fields) } : {}),
  };
}
