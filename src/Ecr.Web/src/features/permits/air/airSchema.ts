import type { PermitType } from '@/features/permits/api/types';

/**
 * Tables of a permit type the emission import fills, found by the ROLE of the table (integ-permit-field-roles): the client knows no
 * type and no table code.
 */
export interface AirSchema {
  readonly typeCode: string;
  readonly sourcesTable: string;
  readonly substancesTable: string;
}

/** `null` - the type has no emission tables. */
export function airSchemaOf(type: Pick<PermitType, 'code' | 'tables'>): AirSchema | null {
  const withRole = (role: string): string | undefined => type.tables.find((table) => table.systemRole === role)?.code;
  const sourcesTable = withRole('air.sources');
  const substancesTable = withRole('air.sourceSubstances');

  return sourcesTable === undefined || substancesTable === undefined ? null : { typeCode: type.code, sourcesTable, substancesTable };
}

/** Tables shown by the "Sources & parameters" tab (not the permit's general table tabs). */
export function airOwnTables(schema: AirSchema): ReadonlySet<string> {
  return new Set([schema.sourcesTable, schema.substancesTable]);
}
