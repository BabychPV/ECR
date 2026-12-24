import { useState, type JSX } from 'react';
import { Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { formatDate } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { activatePermit, deletePermit, endPermit, renewPermit } from '../api/permitsApi';
import type { Permit } from '../api/types';
import { EndEarlyModal } from '../lib/EndEarlyModal';
import { endDateOutOfRangeText, sentenceDate } from '../lib/lifecycleText';
import { PermitsPaths } from '../shell/permitPaths';
import { type LifecycleDialogId } from './lifecycleDialogIds';
import { focusHeadingAfterNavigation, pageHeading } from './focusHeadingAfterNavigation';
import { FurtherFields } from './FurtherFields';
import { furtherBody, furtherErrors, missingFields, type FurtherValues } from './furtherModel';
import { localName } from './names';
import { permitKeys } from './usePermitData';

/** Minimum length of the early-termination reason: a mirror of the server (`EndPermitRequest.reason`). */
export const MinEndReasonLength = 10;

export interface LifecycleDialogsProps {
  readonly permit: Permit;
  readonly dialog: LifecycleDialogId;
  readonly onClose: () => void;
}

/**
 * Activate / End early / Renew / Delete draft (mockup `activate-permit`, `end-permit`, `renew-permit`).
 *
 * These are the permit screen's OWN dialogs: the permit list has its own (`features/permits/list/`). Server refusals
 * (`4092` validity overlap, `4095` already renewed, `4096` wrong state) are shown by `showApiError` from the catalog; after
 * `4096` the permit is re-read, and the buttons match the real state.
 */
export function LifecycleDialogs({ permit, dialog, onClose }: LifecycleDialogsProps): JSX.Element {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [endError, setEndError] = useState<string | null>(null);
  // Fields the type requires now and this permit lacks: an ended permit can't be changed, so the renewal asks for them.
  const missing = missingFields(permit.fields);
  const [added, setAdded] = useState<FurtherValues>({});
  const [checked, setChecked] = useState(false);

  function refresh(next?: Permit): void {
    if (next !== undefined) queryClient.setQueryData(permitKeys.item(permit.id), next);
    void queryClient.invalidateQueries({ queryKey: permitKeys.item(permit.id) });
    void queryClient.invalidateQueries({ queryKey: ['permits', 'list'] });
  }

  function fail(error: unknown): void {
    showApiError(error);
    refresh();
    onClose();
  }

  const activate = useMutation<Permit, Error, void>({
    mutationKey: ['permits', 'item', permit.id, 'activate'],
    mutationFn: () => activatePermit(permit.id),
    onSuccess: (next) => {
      refresh(next);
      showDone(t('permits.page.done.activated', { number: permit.number }));
      onClose();
    },
    onError: fail,
  });

  const end = useMutation<Permit, Error, string>({
    mutationKey: ['permits', 'item', permit.id, 'end'],
    mutationFn: (reason) => endPermit(permit.id, { endDate: null, reason }),
    onSuccess: (next) => {
      refresh(next);
      showDone(t('permits.page.done.ended', { number: permit.number }));
      onClose();
    },
    // PUI-5: the end date is outside the window (the permit started today) - the reason is shown in the dialog, it stays open.
    onError: (error) => {
      const text = endDateOutOfRangeText(error);
      if (text === null) fail(error);
      else setEndError(text);
    },
  });

  const renew = useMutation<Permit, Error, void>({
    mutationKey: ['permits', 'item', permit.id, 'renew'],
    mutationFn: () => (missing.length === 0 ? renewPermit(permit.id) : renewPermit(permit.id, { validTo: null, fields: furtherBody(missing, added) })),
    onSuccess: (next) => {
      refresh();
      showDone(t('permits.page.done.renewed'));
      const previous = pageHeading();
      onClose();
      void navigate(`${PermitsPaths.permits}/${String(next.id)}`);
      focusHeadingAfterNavigation({ previous, expectText: next.number });
    },
    onError: fail,
  });

  const remove = useMutation<void, Error, void>({
    mutationKey: ['permits', 'item', permit.id, 'delete'],
    mutationFn: () => deletePermit(permit.id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['permits', 'list'] });
      showDone(t('permits.page.done.deleted', { number: permit.number }));
      const previous = pageHeading();
      onClose();
      void navigate(PermitsPaths.permits);
      focusHeadingAfterNavigation({ previous });
    },
    onError: fail,
  });

  const from = formatDate(permit.validFrom ?? '');
  const to = formatDate(permit.validTo ?? '');
  // PUI-10: `{to}` stands at the end of the sentence "…to {to}." - the abbreviation period "г." must not be doubled.
  const toEnd = sentenceDate(to);

  // P3-F2: "End this permit early…" and "Delete draft…" are opened by "More" menu items; the item disappears together with the dropdown
  // list, so after Esc focus returns to the "More" button (marked by `data-permit-more` on the permit page).
  const moreButton = (): HTMLElement | null => document.querySelector<HTMLElement>('[data-permit-more]');

  switch (dialog) {
    case 'activate':
      return (
        <ConfirmModal
          opened
          danger={false}
          title={t('permits.page.activate.title', { number: permit.number })}
          consequences={[
            // U-4 (audit 2026-11): the type name in the interface language (like the activation dialog in the list), the code — as a fallback.
            t('permits.page.activate.reads', { type: localName(permit.typeNameL10n) || permit.typeCode, from, to: toEnd }),
            { text: t('permits.page.activate.edits'), note: true },
            { text: t('permits.page.activate.overlap'), note: true },
          ]}
          verb={t('permits.page.activate.verb')}
          isPending={activate.isPending}
          onConfirm={() => activate.mutate()}
          returnFocusTo={moreButton}
          onClose={onClose}
        />
      );
    case 'end':
      return (
        <EndEarlyModal
          opened
          title={t('permits.page.end.title', { number: permit.number })}
          label={t('permits.page.end.reason')}
          description={t('permits.page.end.text')}
          confirmLabel={t('permits.page.end.verb')}
          minLength={MinEndReasonLength}
          isPending={end.isPending}
          error={endError}
          onEdit={() => setEndError(null)}
          onConfirm={(reason) => {
            // The spinner is deferred (usePendingLoading), the button is still clickable: a second click does not send the mutation twice.
            if (end.isPending) return;
            setEndError(null);
            end.mutate(reason);
          }}
          returnFocusTo={moreButton}
          onClose={() => {
            setEndError(null);
            onClose();
          }}
        />
      );
    case 'renew':
      return (
        <ConfirmModal
          opened
          danger={false}
          title={t('permits.page.renew.title', { number: permit.number })}
          consequences={[
            t('permits.page.renew.creates', { date: to }),
            { text: t('permits.page.renew.kept'), note: true },
          ]}
          verb={t('permits.page.renew.verb')}
          isPending={renew.isPending}
          onConfirm={() => {
            setChecked(true);
            if (Object.keys(furtherErrors(missing, added)).length === 0) renew.mutate();
          }}
          returnFocusTo={moreButton}
          onClose={onClose}
        >
          {missing.length === 0 ? null : (
            <Stack gap="sm">
              <Text size="sm">{t('permits.further.renewText')}</Text>
              <FurtherFields
                fields={missing}
                values={added}
                errors={checked ? furtherErrors(missing, added) : {}}
                onChange={(code, value) => setAdded((current) => ({ ...current, [code]: value }))}
              />
            </Stack>
          )}
        </ConfirmModal>
      );
    case 'delete':
      return (
        <ConfirmModal
          opened
          title={t('permits.page.delete.title', { number: permit.number })}
          consequences={[t('permits.page.delete.rows'), { text: t('permits.page.delete.inUse'), note: true }]}
          verb={t('permits.page.delete.verb')}
          isPending={remove.isPending}
          onConfirm={() => remove.mutate()}
          returnFocusTo={moreButton}
          onClose={onClose}
        />
      );
  }
}
