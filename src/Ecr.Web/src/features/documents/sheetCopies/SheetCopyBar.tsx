import { useRef, useState, type JSX } from 'react';
import { Button, Group, Modal, Stack } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { refreshAfterDataChange } from '@/features/grid/refreshAfterDataChange';
import { refreshAllRequiredInputs } from '@/features/grid/requiredInputsServer';
import { LazyConfirmModal } from '@/features/workflow/lazyDialogs';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { hasAnyText, LocalizedInput, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { createSheetCopy, deleteSheetCopy, renameSheetGroup } from './sheetCopyApi';
import { sheetTabKey } from './sheetCopyTypes';

/** Sheet (tab) for which copy actions are shown. */
export interface SheetCopyTarget {
  readonly sheetDefId: number;
  readonly sheetCode: string;
  /** Tab label ("Name 2"). */
  readonly label: string;
  /** Group name without the number, in the catalog languages — the initial value of the rename dialog. */
  readonly groupNameValues: LocalizedValue;
  /** `null` — the original: it cannot be deleted. */
  readonly sheetCopyId: number | null;
  readonly isCopyable: boolean;
  /** TC02: live chat messages of the copy — deleted together with it; `null`/0 — nothing to warn about. */
  readonly chatMessageCount?: number | null;
}

export interface SheetCopyBarProps {
  readonly documentId: number;
  readonly target: SheetCopyTarget;
  /** Adding a copy is allowed (sheet not submitted, period open). */
  readonly canAdd: boolean;
  /** Switch to the tab with the key (`sheetTabKey`). */
  readonly onSelect: (tabKey: string) => void;
}

/**
 * Sheet copy actions above the tab strip: "Add copy", "Rename", "Delete copy" (for a copy only).
 *
 * ⚠ A separate lazy chunk (`D-132`): `DocumentPage` is right at the budget, and a copyable sheet
 * is absent in most documents — the component draws nothing and the page does not load it.
 *
 * ⛔ A server refusal (409 `ECR-DOC-0409`: `sheetCopyIsOriginal`, `sheetCopyHasWorkflow`) is shown by `ErrorAlert`
 * with the catalog text by `messageKey`; there are no own error codes here.
 */
export function SheetCopyBar({ documentId, target, canAdd, onSelect }: SheetCopyBarProps): JSX.Element | null {
  const queryClient = useQueryClient();
  const [renameOpen, setRenameOpen] = useState(false);
  const [deleteOpen, setDeleteOpen] = useState(false);
  const [nameDraft, setNameDraft] = useState<LocalizedValue>({});
  // ⛔ W-4 (audit 2026-11): "Add copy" is a non-idempotent POST (a copy in EVERY period). `loading` blocks the button only
  // after 100 ms (`usePendingLoading`), and `isPending` updates after a re-render: a double click produced two copies.
  // A ref is synchronous.
  const adding = useRef(false);
  // ⛔ B145b: the same for rename "Save". Probe: a double click sent two `PUT …/name`, and a click on the button of a dialog
  // that had already closed (still ~200 ms in the DOM, same draft, button active) — one more. Released after the response and
  // refetch (`onSettled` of the call), so a server refusal leaves the dialog open and allows a retry.
  const renaming = useRef(false);

  const refresh = async (dataChanged: boolean): Promise<void> => {
    // ⚠ Key prefixes: `['document-tables', id, period]` depends on the period, which is not needed here.
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ['document-tables', documentId] }),
      queryClient.invalidateQueries({ queryKey: ['document-tables-status', documentId] }),
      // The list of required inputs is one for the whole document: without this it does not know the copy's tables (F58).
      ...(dataChanged ? [refreshAllRequiredInputs(queryClient, documentId)] : []),
      // A copy added or deleted changes the inputs of the calculation; a new name does not.
      dataChanged
        ? refreshAfterDataChange(queryClient, documentId, { kind: 'document' })
        : queryClient.invalidateQueries({ queryKey: ['document', documentId] }),
    ]);
  };

  const add = useMutation({
    mutationFn: () => createSheetCopy(documentId, target.sheetDefId),
    // The refusal is shown by the panel's own ErrorAlert — without a second global notification.
    meta: { handled: true },
    onSuccess: async (created) => {
      await refresh(true);
      onSelect(sheetTabKey(target.sheetCode, created.sheetCopyId));
    },
  });

  const rename = useMutation({
    mutationFn: () => renameSheetGroup(documentId, target.sheetDefId, { nameL10n: nameDraft }),
    meta: { handled: true },
    onSuccess: async () => {
      setRenameOpen(false);
      await refresh(false);
    },
  });

  const remove = useMutation({
    mutationFn: (sheetCopyId: number) => deleteSheetCopy(documentId, sheetCopyId),
    onSuccess: async () => {
      setDeleteOpen(false);
      // The deleted tab is active — return to the group's original.
      onSelect(sheetTabKey(target.sheetCode, null));
      await refresh(true);
    },
    onError: () => {
      setDeleteOpen(false);
    },
  });
  const addLoading = usePendingLoading(add.isPending);
  const renameLoading = usePendingLoading(rename.isPending);

  const isCopy = target.sheetCopyId !== null;
  if (!target.isCopyable && !isCopy) return null;

  // TC02: the copy's chat is deleted with it — the number is visible before confirmation (0/unknown — no extra line).
  const chatCount = target.chatMessageCount ?? 0;
  const deleteText =
    chatCount > 0
      ? `${t('documents.sheetCopies.deleteText')} ${t('documents.sheetCopies.deleteChat', { n: chatCount })}`
      : t('documents.sheetCopies.deleteText');

  // A failure to add/delete — by banner; we do not offer "retry" (a repeated delete without confirmation).
  const refusal = add.error ?? remove.error;

  return (
    <Stack gap="xs" data-testid="sheet-copy-bar">
      <Group gap="xs" role="group" aria-label={t('documents.sheetCopies.group')}>
        <Button
          size="xs"
          variant="default"
          disabled={!canAdd}
          loading={addLoading}
          data-testid="sheet-copy-add"
          onClick={() => {
            if (adding.current) return;
            adding.current = true;
            remove.reset();
            add.mutate(undefined, {
              onSettled: () => {
                adding.current = false;
              },
            });
          }}
        >
          {t('documents.sheetCopies.add')}
        </Button>
        <Button
          size="xs"
          variant="default"
          data-testid="sheet-copy-rename"
          onClick={() => {
            rename.reset();
            setNameDraft({ ...target.groupNameValues });
            setRenameOpen(true);
          }}
        >
          {t('documents.sheetCopies.rename')}
        </Button>
        {isCopy && (
          <Button
            size="xs"
            variant="outline"
            color="statusError"
            data-testid="sheet-copy-delete"
            onClick={() => {
              add.reset();
              remove.reset();
              setDeleteOpen(true);
            }}
          >
            {t('documents.sheetCopies.delete')}
          </Button>
        )}
      </Group>

      {refusal !== null && <ErrorAlert error={refusal} />}

      <Modal
        opened={renameOpen}
        onClose={() => {
          setRenameOpen(false);
        }}
        title={t('documents.sheetCopies.renameTitle')}
      >
        <Stack>
          <LocalizedInput label={t('documents.sheetCopies.nameLabel')} value={nameDraft} onChange={setNameDraft} required />
          {rename.error !== null && <ErrorAlert error={rename.error} />}
          <Group justify="flex-end">
            <Button
              variant="default"
              onClick={() => {
                setRenameOpen(false);
              }}
            >
              {t('common.cancel')}
            </Button>
            <Button
              disabled={!hasAnyText(nameDraft)}
              loading={renameLoading}
              data-testid="sheet-copy-rename-save"
              onClick={() => {
                if (!renameOpen || renaming.current) return;
                renaming.current = true;
                rename.mutate(undefined, {
                  onSettled: () => {
                    renaming.current = false;
                  },
                });
              }}
            >
              {t('common.save')}
            </Button>
          </Group>
        </Stack>
      </Modal>

      {isCopy && (
        <LazyConfirmModal
          opened={deleteOpen}
          title={t('documents.sheetCopies.deleteTitle', { name: target.label })}
          text={deleteText}
          verb={t('documents.sheetCopies.delete')}
          danger
          isPending={remove.isPending}
          onConfirm={() => {
            if (target.sheetCopyId !== null) remove.mutate(target.sheetCopyId);
          }}
          onClose={() => {
            setDeleteOpen(false);
          }}
        />
      )}
    </Stack>
  );
}
