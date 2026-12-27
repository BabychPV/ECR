import { useEffect, useState, type JSX } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { deleteDocument } from './documentActionsApi';
import { usePeriodName } from './documentPeriod';
import { lostDataHidden, lostDataLines, type LostDataRow } from './lostData';
import { LazyConfirmModal } from '@/features/workflow/lazyDialogs';
import { showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/** /** ✎ b18 D-132: the document delete mutation and the confirmation dialog (chunk on first open). */
export interface DeleteDocumentHostProps {
  readonly documentId: number;
  readonly name: string;
  readonly opened: boolean;
  readonly onClose: () => void;
  /** Server refusal (or `null`) — the banner is drawn by the owner. */
  readonly onError: (error: unknown) => void;
}

export default function DeleteDocumentHost({
  documentId,
  name,
  opened,
  onClose,
  onError,
}: DeleteDocumentHostProps): JSX.Element {
  const queryClient = useQueryClient();
  const periodName = usePeriodName();
  const navigate = useNavigate();

  // ✎ P-1129-ACCESS (R1): the server named whose data will disappear — the dialog asks a second time with the list; `null` — has not asked yet.
  const [lost, setLost] = useState<readonly LostDataRow[] | null>(null);
  const [lostHidden, setLostHidden] = useState(0);

  const remove = useMutation({
    mutationFn: () => deleteDocument(documentId, lost !== null),
    onSuccess: async () => {
      onClose();

      // ⚠ First the list, then the navigation: the person must arrive at the list where
      // the deleted document is already gone, not see it there once more.
      // The key `['documents']` is a prefix of both the list and the summary above it.
      await queryClient.invalidateQueries({ queryKey: ['documents'] });

      showDone(t('documents.deleted', { name }));
      await navigate('/');

      // ⚠ After navigation: while the page is mounted, it would refetch the removed
      // cache — and get a `404` for a document that is already gone.
      queryClient.removeQueries({ queryKey: ['document', documentId] });
      queryClient.removeQueries({ queryKey: ['document-tables', documentId] });
    },
    onError: async (error) => {
      const rows = lostDataLines(error, periodName);
      if (rows !== null && lost === null) {
        setLost(rows);
        setLostHidden(lostDataHidden(error));
        remove.reset();
        return;
      }

      onClose();

      // ⚠ The refusal could have happened because the document state changed behind the back
      // (a sheet submitted from another tab). The reread state hides the button if the
      // document is no longer a draft — the banner with the reason stays.
      await queryClient.invalidateQueries({ queryKey: ['document', documentId] });
    },
  });

  const { reset } = remove;
  useEffect(() => {
    if (opened) {
      reset();
      setLost(null);
      setLostHidden(0);
    }
  }, [opened, reset]);

  useEffect(() => {
    // The first "other people's data exists" refusal is not an error but a second question (`lost`).
    onError(lostDataLines(remove.error) === null ? remove.error : null);
  }, [remove.error, onError]);

  return (
    <LazyConfirmModal
      opened={opened}
      title={t('documents.deleteTitle', { name })}
      text={lost === null ? t('documents.deleteText') : t('documents.deleteLostData')}
      consequences={[
        ...(lost ?? []).map((row) => t('documents.deleteLostRow', { name: row.name, place: row.place, edits: row.edits })),
        ...(lostHidden > 0 ? [t('documents.deleteLostHidden', { count: lostHidden })] : []),
        { text: t('documents.deleteNote'), note: true },
        // ⛔ P1 "hidden sheet": the client sees only visible sheets, so
        // "draft" here is a guess, not a fact. The server verifies (all sheets,
        // including those hidden from this role); its refusal is shown by `refusal`.
        { text: t('documents.deleteServerChecks'), note: true },
      ]}
      verb={lost === null ? t('documents.delete') : t('documents.deleteLostConfirm')}
      danger
      isPending={remove.isPending}
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}
