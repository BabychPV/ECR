import type { PermitTypeColumn } from '../../api/types';
import { textOf } from '../labels';

/**
 * Header roles (the screen of the permit type header). Everything here is pure and works on the data it is given:
 * no role, field or type name is written in the code; the roles come from the caller (`HeaderRoleDef[]`), the
 * fields from `PermitTypeColumn.systemRole`.
 */

/** A role the application or the reports look for in the header of a permit type. */
export interface HeaderRoleDef {
  /** Value stored in `PermitTypeColumn.systemRole`. */
  readonly code: string;
  /** Text key of the role name (shown to people instead of the code). */
  readonly nameKey: string;
  /** Data type of a field that may hold the role (`String`, `Date`, `Bool`, …). */
  readonly dataType: string;
  /** A type without this role cannot be published. */
  readonly required: boolean;
  /**
   * Text keys of the sentences that tell what changes after publishing when the role moves to another field.
   * Parameters: `{role}`, `{from}`, `{to}`, `{count}` (permits of the type). Empty - the general sentence.
   */
  readonly impactKeys?: readonly string[] | undefined;
  /** Code of the group in `HeaderRoleGroup` the role is shown in; empty - the main list. */
  readonly group?: string | undefined;
}

/** A folded group of roles under the main list. */
export interface HeaderRoleGroup {
  readonly code: string;
  /** Text key of the group title; parameters `{used}`, `{total}`. */
  readonly titleKey: string;
  /** Text key of the sentence under the title (optional). */
  readonly noteKey?: string | undefined;
}

/** Role code → code of the field that held it in the published version. */
export type PublishedRoles = Readonly<Record<string, string>>;

export const sameCode = (a: string | null | undefined, b: string | null | undefined): boolean =>
  (a ?? '').toLowerCase() === (b ?? '').toLowerCase();

export function fieldName(column: PermitTypeColumn): string {
  return textOf(column.nameL10n) || column.code;
}

/** The field that holds the role now, if any. */
export function holderOf(columns: readonly PermitTypeColumn[], roleCode: string): PermitTypeColumn | undefined {
  return columns.find((column) => sameCode(column.systemRole, roleCode));
}

export function findColumn(columns: readonly PermitTypeColumn[], code: string | null | undefined): PermitTypeColumn | undefined {
  return code === null || code === undefined ? undefined : columns.find((column) => sameCode(column.code, code));
}

/** The definition of the role held by a field. A field holds at most one role. */
export function roleOf(roles: readonly HeaderRoleDef[], column: PermitTypeColumn): HeaderRoleDef | undefined {
  return roles.find((role) => sameCode(role.code, column.systemRole));
}

/**
 * Sets (or, with `fieldCode === null`, takes away) a role. The role leaves the field that held it, and the new
 * field leaves the role it held before: one field holds one role. Only the changed columns are new objects.
 */
export function withRole(columns: readonly PermitTypeColumn[], roleCode: string, fieldCode: string | null): PermitTypeColumn[] {
  return columns.map((column) => {
    if (fieldCode !== null && sameCode(column.code, fieldCode)) return { ...column, systemRole: roleCode };
    if (sameCode(column.systemRole, roleCode)) return { ...column, systemRole: null };
    return column;
  });
}

export interface FieldOptions {
  /** Fields that may take the role now. */
  readonly offered: readonly PermitTypeColumn[];
  /** Fields of the right type that hold another role: not offered, with the role that holds them. */
  readonly heldByOther: readonly { readonly column: PermitTypeColumn; readonly role: HeaderRoleDef }[];
  /** Fields of another type: not offered; the selector says how many. */
  readonly wrongType: readonly PermitTypeColumn[];
}

/** What a selector of `role` offers and why the rest is missing. */
export function fieldOptions(columns: readonly PermitTypeColumn[], roles: readonly HeaderRoleDef[], role: HeaderRoleDef): FieldOptions {
  const offered: PermitTypeColumn[] = [];
  const heldByOther: { column: PermitTypeColumn; role: HeaderRoleDef }[] = [];
  const wrongType: PermitTypeColumn[] = [];
  for (const column of columns) {
    if (column.dataType !== role.dataType) {
      wrongType.push(column);
      continue;
    }
    const other = roleOf(roles, column);
    if (other !== undefined && !sameCode(other.code, role.code)) heldByOther.push({ column, role: other });
    else offered.push(column);
  }
  return { offered, heldByOther, wrongType };
}

/** Roles whose holder differs from the published version (the role existed there). */
export function movedRoles(
  columns: readonly PermitTypeColumn[],
  roles: readonly HeaderRoleDef[],
  published: PublishedRoles | undefined,
): HeaderRoleDef[] {
  if (published === undefined) return [];
  return roles.filter((role) => {
    const was = published[role.code];
    return was !== undefined && !sameCode(holderOf(columns, role.code)?.code, was);
  });
}

/** Required roles with no field. */
export function missingRoles(columns: readonly PermitTypeColumn[], roles: readonly HeaderRoleDef[]): HeaderRoleDef[] {
  return roles.filter((role) => role.required && holderOf(columns, role.code) === undefined);
}

/** Roles held by a field of another type (an old draft or a type change). */
export function mismatchedRoles(columns: readonly PermitTypeColumn[], roles: readonly HeaderRoleDef[]): HeaderRoleDef[] {
  return roles.filter((role) => {
    const holder = holderOf(columns, role.code);
    return holder !== undefined && holder.dataType !== role.dataType;
  });
}

/** True when nothing in the header stops publishing. */
export function canPublishHeader(columns: readonly PermitTypeColumn[], roles: readonly HeaderRoleDef[]): boolean {
  return missingRoles(columns, roles).length === 0 && mismatchedRoles(columns, roles).length === 0;
}
