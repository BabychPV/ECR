import type { JSX } from 'react';
import { Modal } from '@mantine/core';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focusHooks';
import { DocumentVersionCompare } from '@/features/documents/DocumentVersionCompare';
import { VersionMoves } from '@/features/workflow/VersionMoves';
import { WorkflowHistory } from '@/features/workflow/WorkflowHistory';
import { t } from '@/shared/i18n';

/** What the dialog shows: the transition log or the version comparison. */
export type DocumentLogKind = 'history' | 'compare';

/**
 * Transition log and version comparison of a document (`FR-5.22`, `BE-11b`) in a
 * dialog from the «More» menu (mockup `screen-document.js`: there are no such blocks on the page between the header and
 * the grid; the inspector's «History» is the cell history).
 *
 * ⚠ Mounted only when open: no request before opening (`L2`) and not a single
 * byte in the page chunk — both components arrive with this chunk.
 */
export function DocumentLogDialog({
  kind,
  documentId,
  periodKey,
  year = false,
  onClose,
}: {
  readonly kind: DocumentLogKind;
  readonly documentId: number;
  readonly periodKey: number;
  /** ✎ LAND-YEAR L7b: a «year» document — the transition log for all months of the year, grouped by month. */
  readonly year?: boolean;
  readonly onClose: () => void;
}): JSX.Element {
  useReturnFocusOnUnmount();

  return (
    <Modal
      opened
      onClose={onClose}
      size="lg"
      title={kind === 'history' ? t('workflow.history') : t('document.compare')}
      data-testid={`document-log-dialog-${kind}`}
    >
      {kind === 'history' ? (
        <>
          <WorkflowHistory embedded documentId={documentId} periodKey={periodKey} year={year} />
          <VersionMoves documentId={documentId} periodKey={periodKey} year={year} />
        </>
      ) : (
        <DocumentVersionCompare embedded documentId={documentId} periodKey={periodKey} />
      )}
    </Modal>
  );
}
