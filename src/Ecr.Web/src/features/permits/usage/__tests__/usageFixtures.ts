import type { PermitUsage, PermitUsageItem } from '../../api/usagesApi';

/** Header place: the `PERMIT` field of document 2/202606 of project LAND. */
export function headerItem(over: Partial<PermitUsageItem> = {}): PermitUsageItem {
  return {
    kind: 'header',
    documentId: 2,
    documentKey: 'LAND-2026-06',
    projectId: 1,
    projectCode: 'LAND',
    periodKey: null,
    sheetCode: null,
    sheetNameL10n: null,
    tableCode: null,
    tableNameL10n: null,
    rowKey: null,
    rowOrdinal: null,
    fieldCode: 'PERMIT',
    fieldLabelL10n: { en: 'Permit number', ru: 'Номер разрешения' },
    validFrom: null,
    ...over,
  };
}

/** Cell place: the `PCOL` column of row 3 of the "Water use" table of the "Water" sheet. */
export function cellItem(over: Partial<PermitUsageItem> = {}): PermitUsageItem {
  return {
    kind: 'cell',
    documentId: 2,
    documentKey: 'LAND-2026-06',
    projectId: 1,
    projectCode: 'LAND',
    periodKey: 202606,
    sheetCode: 'WATER',
    sheetNameL10n: { en: 'Water' },
    tableCode: 'USE',
    tableNameL10n: { en: 'Water use' },
    rowKey: 'R3',
    // Order from 0 (as the server returns it): the third row on screen is "Row 3".
    rowOrdinal: 2,
    fieldCode: 'PCOL',
    fieldLabelL10n: { en: 'Permit' },
    validFrom: null,
    ...over,
  };
}

/**
 * B128c: permit history entry of row 3 of the "Water use" table — a later permit from 10.06.2026 (segment: no period);
 * B136: the link is to period 202606 (the server's `linkPeriodKey`).
 */
export function historyItem(over: Partial<PermitUsageItem> = {}): PermitUsageItem {
  return cellItem({ kind: 'history', periodKey: null, rowOrdinal: null, validFrom: '2026-06-10', linkPeriodKey: 202606, ...over });
}

export function usage(items: readonly PermitUsageItem[], over: Partial<PermitUsage> = {}): PermitUsage {
  return {
    permitId: 42,
    documentCount: new Set(items.map((item) => item.documentId)).size,
    linkCount: items.filter((item) => item.kind !== 'history').length,
    truncated: false,
    items: [...items],
    historyDocumentCount: 0,
    historyLinkCount: items.filter((item) => item.kind === 'history').length,
    ...over,
  };
}
