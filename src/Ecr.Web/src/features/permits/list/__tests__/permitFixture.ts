import type { PermitListItem } from '../../api/types';

/** /** A permit list row for PM-07 tests; fields not named have safe values. */
export function makePermit(id: number, patch: Partial<PermitListItem> = {}): PermitListItem {
  return {
    id,
    number: `KZ-${String(id)}`,
    typeCode: 'AirEmission',
    typeNameL10n: { en: 'Air emission permit', ru: 'Разрешение на выбросы' },
    location: 'Central processing facility',
    status: 'Active',
    issueDate: '2026-01-01',
    validFrom: '2026-01-01',
    validTo: '2027-01-01',
    actualEnd: null,
    endsInDays: 300,
    rowCount: 10,
    tableCount: 2,
    boundSheetCount: 1,
    usedInDocumentCount: 0,
    updatedAt: '2026-10-01T08:00:00Z',
    updatedByDisplayName: 'A. Operator',
    ...patch,
  };
}

/**
 * Four permits from the mockup: valid, expiring soon; valid without readers; a draft; expired.
 * Two types: air and water.
 */
export const FixturePermits: readonly PermitListItem[] = [
  makePermit(1, { number: 'KZ01TST00000001', endsInDays: 40, boundSheetCount: 3, rowCount: 43, usedInDocumentCount: 12 }),
  makePermit(2, {
    number: 'KZ02TST00000002',
    typeCode: 'WaterDischarge',
    typeNameL10n: { en: 'Water discharge permit' },
    location: 'Offshore complex',
    tableCount: 1,
    boundSheetCount: 0,
    endsInDays: 200,
  }),
  makePermit(3, { number: 'DRAFT-2027', status: 'Draft', validFrom: '2027-01-01', validTo: '2028-01-01', endsInDays: null, boundSheetCount: 0 }),
  makePermit(4, {
    number: 'OLD-2024',
    status: 'Expired',
    validFrom: '2024-01-01',
    validTo: '2025-01-01',
    actualEnd: '2024-09-01',
    endsInDays: null,
    boundSheetCount: 2,
  }),
];
