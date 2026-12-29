import { Suspense, useEffect, useState, type JSX } from 'react';
import { Menu } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { DocumentLogKind } from './DocumentLogDialog';
import { onCompareVersionsRequest } from './header/headSignals';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/**
 * The dialog is a separate chunk (`D-132`): together with the log and comparison it is not
 * needed at the moment of the page's first paint and must not increase its budget.
 */
const DocumentLogDialog = lazyPart(async () => ({
  default: (await import('./DocumentLogDialog')).DocumentLogDialog,
}), DialogNotLoaded);

interface DocumentLogActions {
  /** "More" menu items: "History" and "Compare versions". */
  readonly menuItems: readonly JSX.Element[];

  /** The dialog is outside the menu: the menu unmounts its content as soon as it closes. */
  readonly dialog: JSX.Element | null;
}

/**
 * "History" (sheet transition log) and "Compare versions" (FR-5.22) — items of the
 * "More" menu instead of two large links between the header and the grid (mockup
 * `screen-document.js`: they are not on the page).
 */
export function useDocumentLogActions({
  documentId,
  periodKey,
  year = false,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  /** ✎ LAND-YEAR L7b: a "year" document — "History" shows the transitions of all months of the year, grouped by month. */
  readonly year?: boolean;
}): DocumentLogActions {
  const [kind, setKind] = useState<DocumentLogKind | null>(null);
  // ✎ doc-head-a2 (defect 3): "Recalculated after submit · Compare with submitted" in the header opens this same version comparison.
  useEffect(() => onCompareVersionsRequest(() => setKind('compare')), []);

  return {
    menuItems: [
      <Menu.Item key="log-history" onClick={() => setKind('history')} data-document-log="history">
        {t('workflow.history')}
      </Menu.Item>,
      <Menu.Item key="log-compare" onClick={() => setKind('compare')} data-document-log="compare">
        {t('document.compare')}
      </Menu.Item>,
    ],
    dialog:
      kind === null ? null : (
        <Suspense fallback={null}>
          <DocumentLogDialog
            kind={kind}
            documentId={documentId}
            periodKey={periodKey}
            year={year}
            onClose={() => setKind(null)}
          />
        </Suspense>
      ),
  };
}
