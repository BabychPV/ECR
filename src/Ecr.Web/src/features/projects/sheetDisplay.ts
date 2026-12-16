import { localized } from '@/shared/i18n/localized';

/** Аркуш у відповідях готовності: код, назва мовами каталогу (плаский словник `{мова: текст}`), номер копії. */
export interface SheetNameSource {
  readonly sheetCode: string;
  readonly sheetName: Readonly<Record<string, string>>;
  readonly copyOrdinal: number;
}

/**
 * Код аркуша з номером копії («F1 #2»).
 */
export function sheetCodeLabel(sheet: Pick<SheetNameSource, 'sheetCode' | 'copyOrdinal'>): string {
  return sheet.copyOrdinal > 1 ? `${sheet.sheetCode} #${String(sheet.copyOrdinal)}` : sheet.sheetCode;
}

/**
 * Назва аркуша для людини — та сама, що на вкладках документа, з номером копії; немає назви в каталозі — код.
 *
 * ⚠ Сервер віддає назву ПЛАСКИМ словником (`{"en":"…"}`), а `localized()` читає обгортку `{values}`: передати словник
 * прямо — значить завжди отримати порожньо й показати лише код (b78, «Submitted, not approved»).
 */
export function sheetDisplayName(sheet: SheetNameSource): string {
  const name = localized({ values: sheet.sheetName }).trim();
  if (name === '') return sheetCodeLabel(sheet);
  return sheet.copyOrdinal > 1 ? `${name} #${String(sheet.copyOrdinal)}` : name;
}
