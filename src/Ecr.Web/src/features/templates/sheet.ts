import type { SheetDto } from '@/api/types';
import type { LocalizedValue } from '@/shared/ui/LocalizedInput';

/**
 * Чернетка аркуша в редакторі (`ФВ-2.1`).
 *
 * ⚠ A type separate from `SheetDto`. The DTO has `id` and `tables` — both are counted by the
 * server, and the form does not manage them: `tables` is created by the next slice
 * (`TableDef`), and `id` appears only after saving.
 */
export interface SheetDraft {
  /** The sheet code; does not change after creation — it is its address in the API. */
  readonly code: string;
  readonly nameL10n: LocalizedValue;
  readonly ordinal: number | null;
  readonly sheetGroup: string;
  readonly isMandatory: boolean;
  readonly isVisible: boolean;
  /** Whether the sheet can be copied in a document (`SheetDto.isCopyable`). */
  readonly isCopyable: boolean;

  /** Whether this is a new draft: the code of a new one can still be typed. */
  readonly isNew: boolean;
}

/** An empty draft of a new sheet. */
export function emptyDraft(nextOrdinal: number): SheetDraft {
  return {
    code: '',
    nameL10n: {},
    ordinal: nextOrdinal,
    sheetGroup: '',
    isMandatory: false,
    isVisible: true,
    isCopyable: false,
    isNew: true,
  };
}

/** A draft from an existing sheet — for editing. */
export function draftOf(sheet: SheetDto): SheetDraft {
  return {
    code: sheet.code,
    nameL10n: { ...(sheet.nameL10n.values ?? {}) },
    ordinal: sheet.ordinal,
    sheetGroup: sheet.sheetGroup ?? '',
    isMandatory: sheet.isMandatory,
    isVisible: sheet.isVisible,
    isCopyable: sheet.isCopyable,
    isNew: false,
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
export type SheetBlocker = 'CodeEmpty' | 'CodeInvalid' | 'Name';

/**
 * Why the draft cannot be saved yet; `null` — it can.
 *
 * ⛔ Not a copy of the server rules, but the same question asked earlier: the server
 * rejects an invalid code `ECR-CFG-0422` itself too, the form just does not send over the
 * network what will surely come back as a refusal.
 */
export function whyCannotSave(draft: SheetDraft): SheetBlocker | null {
  if (draft.code.trim().length === 0) return 'CodeEmpty';
  if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(draft.code)) return 'CodeInvalid';

  if (Object.values(draft.nameL10n).every((text) => text.trim().length === 0)) return 'Name';

  return null;
}
