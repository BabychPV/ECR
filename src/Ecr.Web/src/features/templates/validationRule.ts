import type { ValidationSeverity } from '@/api/types';
import type { LocalizedValue } from '@/shared/ui/LocalizedInput';

/**
 * The draft of a table validation rule in the editor (W5.4, a continuation of
 * `ФВ-2.1`..`ФВ-2.5` на `ValidationRule`).
 *
 * ⚠ A type separate from `ValidationRuleDto` — the same reason as in
 * `SheetDraft`: `id` and `tableDefId` are counted by the server, the form does not manage them.
 */
export interface ValidationRuleDraft {
  /** The rule code; does not change after creation — it is its address in the API. */
  readonly code: string;
  readonly severity: ValidationSeverity;
  readonly scope: number;
  readonly expression: string;
  readonly messageL10n: LocalizedValue;
  readonly columnDefId: number | null;
  readonly isActive: boolean;

  /** Whether this is a new draft: the code of a new one can still be typed. */
  readonly isNew: boolean;
}

/** The rule scope: 0 Cell, 1 Row, 2 Table, 3 Document. */
export const ValidationScopes: readonly { value: number; label: string }[] = [
  { value: 0, label: 'Cell' },
  { value: 1, label: 'Row' },
  { value: 2, label: 'Table' },
  { value: 3, label: 'Document' },
];

/** An empty draft of a new rule. */
export function emptyValidationRuleDraft(): ValidationRuleDraft {
  return {
    code: '',
    severity: 'Error',
    scope: 0,
    expression: '',
    messageL10n: {},
    columnDefId: null,
    isActive: true,
    isNew: true,
  };
}

/**
 * What exactly prevents saving the draft.
 *
 * ⛔ Q-336 (`table.ts`) split the same blocker into `CodeEmpty` and
 * `CodeInvalid` — here is the same reason: `'Code'` as one value covered both an
 * empty field and a code with invalid characters, so the message "give the code
 * a code" did not change when the cause was actually the characters, not an empty
 * field.
 */
export type ValidationRuleBlocker = 'CodeEmpty' | 'CodeInvalid' | 'Expression' | 'Message';

/**
 * Why the draft cannot be saved yet; `null` — it can.
 *
 * ⛔ Not a copy of the server rules: the server rejects an invalid code
 * `ECR-CFG-0422` itself, the form just does not send over the network what will surely come back as
 * a refusal.
 */
export function whyCannotSaveValidationRule(draft: ValidationRuleDraft): ValidationRuleBlocker | null {
  if (draft.code.trim().length === 0) return 'CodeEmpty';
  if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(draft.code)) return 'CodeInvalid';
  if (draft.expression.trim().length === 0) return 'Expression';
  if (Object.values(draft.messageL10n).every((text) => text.trim().length === 0)) return 'Message';

  return null;
}
