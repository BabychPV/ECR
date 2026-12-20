import type { JSX } from 'react';
import { fetchStructureExport } from '@/features/audit/api';
import { useAuditSort } from '@/features/audit/auditSort';
import { AuditExportButton } from '@/features/audit/AuditExportButton';
import { useUrlNumber, useUrlState } from '@/shared/ui/useUrlState';

/** File name when the server did not send `Content-Disposition`. */
const FallbackExportFileName = 'audit-structure.csv';

/**
 * «Export CSV» of the structure changes journal (`BE-16`).
 *
 * ⛔ Filters and order are the same as the person sees: the window comes from the page, `entityType`/`changedBy`/`sort`
 * are read from the address with the same keys as in `StructureChangesPanel`.
 */
export function StructureExportButton({ from, to }: { from: string; to: string }): JSX.Element | null {
  const [entityType] = useUrlState('entityType');
  const [changedBy] = useUrlNumber('changedBy');
  const [sort] = useAuditSort();

  return (
    <AuditExportButton
      tab="structure"
      from={from}
      to={to}
      fallbackName={FallbackExportFileName}
      load={() => fetchStructureExport({ from, to, entityType, changedByUserId: changedBy, sort })}
    />
  );
}
