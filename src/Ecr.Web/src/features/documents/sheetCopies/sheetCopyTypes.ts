import type { DocumentTableDto, RenameSheetGroupRequest, SheetCopyCreated } from '@/api/types';
import { localized } from '@/shared/i18n/localized';

/*
 * Sheet copy types — generated (`schema.d.ts`): `DocumentTableDto.sheetCopyId` / `copyOrdinal` /
 * `isCopyable` / `displayNameL10n`, `SheetDto.isCopyable`, `SheetCopyCreated`, `RenameSheetGroupRequest`.
 */

export type { RenameSheetGroupRequest, SheetCopyCreated };

/** Table copy fields with a normalized `sheetCopyId` (`undefined` / `null` — the original). */
export interface TableCopyFields {
  /** `null` — the original. */
  readonly sheetCopyId: number | null;
  /** 1 — the original; copies are numbered after it. */
  readonly copyOrdinal: number;
  readonly displayNameL10n: DocumentTableDto['displayNameL10n'];
  readonly isCopyable: boolean;
}

/** Table copy fields; `sheetCopyId` is optional in the contract — `undefined` is read as the original. */
export function copyFieldsOf(table: DocumentTableDto): TableCopyFields {
  return {
    sheetCopyId: table.sheetCopyId ?? null,
    copyOrdinal: table.copyOrdinal,
    displayNameL10n: table.displayNameL10n,
    isCopyable: table.isCopyable,
  };
}

/** Tab key: original — the sheet code (the `?sheet=` address is unchanged), copy — `code~id`. */
export function sheetTabKey(sheetCode: string, sheetCopyId: number | null): string {
  return sheetCopyId === null ? sheetCode : `${sheetCode}~${String(sheetCopyId)}`;
}

/**
 * Key in `DocumentSummary.sheetStates`: original — `CODE`, copy — `CODE#sheetCopyId`
 * (server contract; differs from the tab key `code~id`).
 */
export function sheetStateKey(sheetCode: string, sheetCopyId: number | null): string {
  return sheetCopyId === null ? sheetCode : `${sheetCode}#${String(sheetCopyId)}`;
}

/** A `sheetStates` key belongs to a copy (`CODE#id`), not to a separate template sheet. */
export function isCopyStateKey(key: string): boolean {
  return /#\d+$/.test(key);
}

/**
 * Tab label.
 *
 * Decision: a copy — "<Name> N" (N = `copyOrdinal`); the original — "<Name>", and when the group has copies —
 * "<Name> 1", so that the group's tabs read as a series 1, 2, 3 and the original does not differ from copies merely
 * by lacking a number.
 */
export function sheetTabLabel(name: string, copyOrdinal: number, isCopy: boolean, groupHasCopies: boolean): string {
  return isCopy || groupHasCopies ? `${name} ${String(copyOrdinal)}` : name;
}

/**
 * Group name WITHOUT the number, from the server's displayed name.
 *
 * ✎ debt-1109 SHEETNAME-P3 (F13 p218): the server returns `displayNameL10n` already with a number — "<Name> N" (`SheetCopyNaming.
 * Display`, when the group has copies; without copies — the name as is), and the client added the number once more: "Raft 1 1". The trailing number `N`
 * is stripped here, and `sheetTabLabel` puts it once.
 */
export function stripCopyOrdinal(name: string, copyOrdinal: number): string {
  const suffix = ` ${String(copyOrdinal)}`;

  return name.endsWith(suffix) && name.length > suffix.length ? name.slice(0, -suffix.length) : name;
}

/** Sheet group name: the name in the document (from the displayed name, without number), otherwise the template name. */
export function groupNameOf(table: DocumentTableDto, groupHasCopies: boolean): string {
  const display = localized(table.displayNameL10n);

  // Without copies the server adds no number — the name "Unit 1" given by the person is not touched.
  return (display === '' || !groupHasCopies ? display : stripCopyOrdinal(display, table.copyOrdinal)) || localized(table.sheetNameL10n) || '—';
}

/** Group name in all languages without the number — for the rename dialog. */
export function groupNameValuesOf(table: DocumentTableDto, groupHasCopies: boolean): Record<string, string> {
  const values = (table.displayNameL10n ?? table.sheetNameL10n).values ?? {};

  return Object.fromEntries(
    Object.entries(values).map(([lang, value]) => [
      lang,
      table.displayNameL10n === null || table.displayNameL10n === undefined || !groupHasCopies
        ? value
        : stripCopyOrdinal(value, table.copyOrdinal),
    ]),
  );
}
