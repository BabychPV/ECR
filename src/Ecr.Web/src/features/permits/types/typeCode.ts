/**
 * Permit type code from its name (wizard "New permit type", PM-08a).
 *
 * Mockup (`screens-permits.js`, `onApply`): remove everything except Latin letters, digits, and spaces, and
 * capitalize each word. The server requires `^[A-Za-z][A-Za-z0-9_]{0,63}$`
 * (`CreatePermitTypeRequest.code`), so spaces between words disappear (`Noise permit` → `NoisePermit`).
 */

/** Valid type code (a mirror of the server rule). */
export const TypeCodePattern = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;

/** Code from a name; an empty string if the name has no Latin letter or digit. */
export function deriveTypeCode(name: string): string {
  return name
    .replace(/[^A-Za-z0-9 ]/g, '')
    .replace(/(?:^| +)([A-Za-z0-9])/g, (_match, first: string) => first.toUpperCase())
    .replace(/ +/g, '');
}

/** Whether the code suits the server. */
export function isValidTypeCode(code: string): boolean {
  return TypeCodePattern.test(code);
}

/** What is wrong with the name of a new type; `null` — all fine. */
export type NewTypeProblem = 'required' | 'codeInvalid' | 'nameTaken' | 'codeTaken';

/** An already existing type: code and names in all languages. */
export interface ExistingType {
  readonly code: string;
  readonly nameL10n: Readonly<Record<string, string>>;
}

/**
 * Validation of the name before creating a type (mockup: name is required, a duplicate name — "A type with this name
 * exists"). Additionally: the code from the name must suit the server and be free — otherwise the server would answer
 * `409 ECR-PRM-4091` already at the summary step.
 */
export function checkNewTypeName(name: string, existing: readonly ExistingType[]): NewTypeProblem | null {
  const trimmed = name.trim();
  if (trimmed.length === 0) return 'required';

  const wanted = normalizeTypeName(trimmed);
  if (existing.some((item) => Object.values(item.nameL10n).some((other) => normalizeTypeName(other) === wanted))) {
    return 'nameTaken';
  }

  const code = deriveTypeCode(trimmed);
  if (!isValidTypeCode(code)) return 'codeInvalid';

  return existing.some((item) => item.code.toLocaleLowerCase() === code.toLocaleLowerCase()) ? 'codeTaken' : null;
}

/** Name for the "already exists" comparison: without surrounding spaces and case. */
export function normalizeTypeName(name: string): string {
  return name.trim().toLocaleLowerCase();
}
