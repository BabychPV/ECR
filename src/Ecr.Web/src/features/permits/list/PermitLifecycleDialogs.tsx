import { useRef, useState, type JSX } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useNavigate } from "react-router-dom";
import { usePendingLoading } from "@/features/common/usePendingLoading";
import { formatDate } from "@/shared/format";
import { language, t } from "@/shared/i18n";
import { ConfirmModal } from "@/shared/ui/ConfirmModal";
import { showApiError, showDone } from "@/shared/ui/notify";
import type { PermitListItem } from "../api/types";
import { EndEarlyModal } from "../lib/EndEarlyModal";
import { endDateOutOfRangeText, isFieldsRequired, sentenceDate } from "../lib/lifecycleText";
import { DialogParam } from "../permit/lifecycleDialogIds";
import { permitKeys } from "../permit/permitQueries";
import {
  permitHref,
  permitTypeName,
  type PermitAction,
} from "./permitsListModel";
import {
  useActivatePermit,
  useDeletePermit,
  useEndPermit,
  useRenewPermit,
} from "./usePermits";

/** Minimum length of the early-termination reason: a mirror of the server (`endReasonTooShort`, `{min}`). */
export const MinEndReasonLength = 10;

export interface PermitActionTarget {
  readonly item: PermitListItem;
  readonly action: PermitAction;
}

export interface PermitLifecycleDialogsProps {
  /** What is being confirmed now; `null` — no dialogs. */
  readonly target: PermitActionTarget | null;
  readonly onClose: () => void;
}

function range(item: PermitListItem): { from: string; to: string } {
  return {
    from: item.validFrom === null ? "" : formatDate(item.validFrom),
    to: item.validTo === null ? "" : formatDate(item.validTo),
  };
}

/**
 * Permit lifecycle dialogs from the list (mockup `activate-permit`, `end-permit`, `renew-permit`; plus
 * "Delete draft"): activation, early termination with a reason, renewal, draft deletion. One action at a time.
 *
 * ⛔ A server refusal is shown by `showApiError` — the text is taken from the catalog by `messageKey` (`4092` overlap, `4096`
 * wrong state, `4095` already renewed). On refusal the dialog stays open: the person sees the reason and does not
 * lose the entered termination reason.
 * Renewal leads to a new draft (as in the mockup), the rest stay in the list.
 */
export function PermitLifecycleDialogs({
  target,
  onClose,
}: PermitLifecycleDialogsProps): JSX.Element {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const activate = useActivatePermit();
  const end = useEndPermit();
  const renew = useRenewPermit();
  const remove = useDeletePermit();
  const lang = language();
  const [endError, setEndError] = useState<string | null>(null);
  const activatePending = usePendingLoading(activate.isPending);
  const renewPending = usePendingLoading(renew.isPending);
  const removePending = usePendingLoading(remove.isPending);
  // ⛔ The double-click guard is in a ref, not in isPending: the second click arrives before the re-render.
  const busy = useRef(false);
  const once = (start: (settled: () => void) => void): void => {
    if (busy.current) return;
    busy.current = true;
    start(() => {
      busy.current = false;
    });
  };

  const item = target?.item;
  const action = target?.action;

  // P3-F2: the dialog is opened by a row menu item, and the item disappears together with the dropdown. After closing (`target === null`)
  // the permit is already unknown, so the id is remembered; focus returns to the "⋯" of this row.
  const lastId = useRef<number | null>(null);
  if (item !== undefined) lastId.current = item.id;
  const rowMenuButton = (): HTMLElement | null =>
    lastId.current === null ? null : document.querySelector<HTMLElement>(`[data-permit-menu="${String(lastId.current)}"]`);
  const number = item?.number ?? "";
  const { from, to } = item === undefined ? { from: "", to: "" } : range(item);

  return (
    <>
      <ConfirmModal
        opened={action === "activate"}
        title={t("permits.list.activate.title", { number })}
        verb={t("permits.list.activate.verb")}
        consequences={[
          t("permits.list.activate.reads", {
            type: item === undefined ? "" : permitTypeName(item, lang),
            from,
            // PUI-10: `{to}` ends the sentence - "г." + the template's period gave "г.." (ru).
            to: sentenceDate(to),
          }),
          { text: t("permits.list.activate.editable"), note: true },
          { text: t("permits.list.activate.overlap"), note: true },
        ]}
        isPending={activatePending}
        onConfirm={() => {
          if (item === undefined) return;
          once((settled) =>
            activate.mutate(item.id, {
              onSuccess: () => {
                showDone(t("permits.list.done.activated", { number }));
                onClose();
              },
              onError: showApiError,
              onSettled: settled,
            }),
          );
        }}
        returnFocusTo={rowMenuButton}
        onClose={onClose}
      />

      <EndEarlyModal
        opened={action === "end"}
        title={t("permits.list.end.title", { number })}
        label={t("permits.list.end.reason")}
        description={t("permits.list.end.text")}
        confirmLabel={t("permits.list.end.verb")}
        minLength={MinEndReasonLength}
        isPending={end.isPending}
        error={endError}
        onEdit={() => setEndError(null)}
        onConfirm={(reason) => {
          if (item === undefined) return;
          setEndError(null);
          once((settled) =>
            end.mutate(
              { id: item.id, body: { reason, endDate: null } },
              {
                onSuccess: () => {
                  showDone(t("permits.list.done.ended", { number }));
                  onClose();
                },
                // PUI-5: a permit that started today cannot be terminated early - the reason is in the dialog, in human dates.
                onError: (error) => {
                  const text = endDateOutOfRangeText(error);
                  if (text === null) showApiError(error);
                  else setEndError(text);
                },
                onSettled: settled,
              },
            ),
          );
        }}
        returnFocusTo={rowMenuButton}
        onClose={() => {
          setEndError(null);
          onClose();
        }}
      />

      <ConfirmModal
        opened={action === "renew"}
        title={t("permits.list.renew.title", { number })}
        verb={t("permits.list.renew.verb")}
        consequences={[
          t("permits.list.renew.copy", { from: to }),
          { text: t("permits.list.renew.kept"), note: true },
          { text: t("permits.list.renew.switch"), note: true },
        ]}
        isPending={renewPending}
        onConfirm={() => {
          if (item === undefined) return;
          once((settled) =>
            renew.mutate(item.id, {
              onSuccess: (created) => {
                showDone(t("permits.list.done.renewed"));
                onClose();
                void navigate(permitHref(created.id));
              },
              // The type requires a field this permit lacks: the same dialog on the page of the permit asks for it.
              onError: (error) => {
                if (!isFieldsRequired(error)) {
                  showApiError(error);
                  return;
                }
                onClose();
                // A permit read earlier doesn't have the field yet, and the page would open the dialog without it.
                queryClient.removeQueries({ queryKey: permitKeys.item(item.id) });
                void navigate(`${permitHref(item.id)}?${DialogParam}=renew`);
              },
              onSettled: settled,
            }),
          );
        }}
        returnFocusTo={rowMenuButton}
        onClose={onClose}
      />

      <ConfirmModal
        opened={action === "delete"}
        title={t("permits.list.delete.title", { number })}
        verb={t("permits.list.delete.verb")}
        danger
        consequences={[
          t("permits.list.delete.removed"),
          { text: t("permits.list.delete.onlyDraft"), note: true },
        ]}
        isPending={removePending}
        onConfirm={() => {
          if (item === undefined) return;
          once((settled) =>
            remove.mutate(item.id, {
              onSuccess: () => {
                showDone(t("permits.list.done.deleted", { number }));
                onClose();
              },
              onError: showApiError,
              onSettled: settled,
            }),
          );
        }}
        returnFocusTo={rowMenuButton}
        onClose={onClose}
      />
    </>
  );
}
