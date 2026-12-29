import { usePeriodName } from '@/features/documents/documentPeriod';
import { useRef, useState, type JSX } from 'react';
import { Button, Group, SegmentedControl, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { formatMonthName } from '@/shared/format';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { DetailDrawer } from '@/shared/ui/DetailDrawer';
import { useSession } from '@/shared/session/useSession';
import { showApiError, showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { useUrlState } from '@/shared/ui/useUrlState';
import {
  copyEditAssignment,
  createEditorSet,
  deleteEditAssignment,
  reassignEditAssignmentIssuer,
  getEditAssignments,
  getEditorSets,
  upsertEditAssignment,
  returnEditAssignment,
  transferDocumentOwner,
  validateEditAssignment,
} from './api';
import { OwnerTransferModal, ParticipantModal, type ParticipantChoice, type ParticipantSheet } from './ParticipantDialogs';
import { AssignWizard, emptyAssignData, resolveUsers, type AssignWizardData } from './AssignWizard';
import { AssignmentsMatrix, type MatrixActions, type MatrixView } from './AssignmentsMatrix';
import { useDrawerFocus } from './useDrawerFocus';
import { awaitingValidationCount, isHandoff, levelOf, makeSlice, nextMonthSlice, sameSlice, sliceLabel } from './model';
import { ReturnReasonMaxLength, type EditAssignment, type EditAssignmentsList } from './types';

/** Value of the drawer's `?panel=` (one place — the menu and the drawer read from here). */
export const EditAssignmentsPanelId = 'edit-assignments';

/** Value of the wizard's `?dialog=`. */
const WizardDialogId = 'edit-assignment-wizard';

/** Whom «Return» affects by default: active executors in the `Filled` state. */
function returnableNames(a: EditAssignment): string {
  return a.recipients
    .filter((r) => r.isActive && r.status === 'Filled')
    .map((r) => r.displayName)
    .join(', ');
}

export interface EditAssignmentsDrawerProps {
  readonly documentId: number;
  /** Document sheets (and their tables — for the participant's scope, D-443). */
  readonly sheets: readonly ParticipantSheet[];
}

/**
 * The «Edit access» drawer (EA-5a): matrix «month × executor × status», the handover
 * wizard, «Save as set», «Repeat for the next month», Validate/Return.
 *
 * ⛔ The client decides nothing about rights: what can be handed over, to whom and whether the owner's rights suffice —
 * is answered by the server (`422 delegationExceedsOwnRights` is shown in the summary step). Here only
 * the display of states and the transition calls.
 */
export function EditAssignmentsDrawer({ documentId, sheets }: EditAssignmentsDrawerProps): JSX.Element {
  const queryClient = useQueryClient();
  const periodName = usePeriodName();
  const [panel] = useUrlState('panel');
  const [dialog, setDialog] = useUrlState('dialog');
  const opened = panel === EditAssignmentsPanelId;

  const [view, setView] = useState<MatrixView>('months');
  const [seed, setSeed] = useState<AssignWizardData>(emptyAssignData);
  const [announce, setAnnounce] = useState('');
  const [validating, setValidating] = useState<EditAssignment | null>(null);
  const [returning, setReturning] = useState<EditAssignment | null>(null);
  const [removing, setRemoving] = useState<EditAssignment | null>(null);
  const [participantOpen, setParticipantOpenState] = useState(false);
  // PB2-P2-3: the participant dialog is removed from the tree right after closing, and Mantine `returnFocus` has nowhere to
  // return focus - it fell on BODY. We return it to the «Add participant» button (Grant, Esc, Cancel).
  const participantTrigger = useRef<HTMLButtonElement>(null);
  const setParticipantOpen = (open: boolean): void => {
    setParticipantOpenState(open);
    if (!open) setTimeout(() => participantTrigger.current?.focus(), 0);
  };
  const [ownerOpen, setOwnerOpen] = useState(false);

  // Simulation «through the user's eyes» is view only: no transitions (design §2.4: ¬simulation).
  const session = useSession();
  const simulating = session.data?.isSimulation === true;

  const query = useQuery({
    queryKey: queryKeys.editAssignments.forDocument(documentId),
    queryFn: () => getEditAssignments(documentId),
    enabled: opened,
  });
  // PB2-P2-3: focus into the drawer on opening, to «More» after Esc/closing.
  useDrawerFocus(EditAssignmentsPanelId, opened, !query.isPending);
  const sets = useQuery({ queryKey: queryKeys.editAssignments.editorSets(), queryFn: getEditorSets, enabled: opened && dialog === WizardDialogId });

  const refresh = (): Promise<void> => queryClient.invalidateQueries({ queryKey: queryKeys.editAssignments.all() });
  const done = (message: string): void => {
    setAnnounce(message);
    showDone(message);
  };

  const data: EditAssignmentsList | undefined = query.data;
  const assignments = data?.assignments ?? [];
  const awaiting = awaitingValidationCount(assignments);

  // ⚠ `onError` is declared in `mutate()`, while the global `queryClient` net looks at the MUTATION's options: without
  // `meta.handled` the second refusal would show as two toasts in a row.
  const handled = { handled: true } as const;

  const validate = useMutation({
    meta: handled,
    mutationFn: (a: EditAssignment) => validateEditAssignment(documentId, a.id, a.version),
    onSuccess: (_, a) => {
      setValidating(null);
      done(t('editAssign.done.validated', { slice: sliceLabel(a.slice, periodName) }));
    },
    onError: showApiError,
    onSettled: refresh,
  });

  const giveBack = useMutation({
    meta: handled,
    mutationFn: ({ a, reason }: { a: EditAssignment; reason: string }) =>
      returnEditAssignment(documentId, a.id, { reason, baseVersion: a.version, userIds: null }),
    onSuccess: (_, { a }) => {
      setReturning(null);
      done(t('editAssign.done.returned', { slice: sliceLabel(a.slice, periodName) }));
    },
    onError: showApiError,
    onSettled: refresh,
  });

  const remove = useMutation({
    meta: handled,
    mutationFn: (a: EditAssignment) => deleteEditAssignment(documentId, a.id),
    onSuccess: (_, a) => {
      setRemoving(null);
      done(t('editAssign.done.removed', { slice: sliceLabel(a.slice, periodName) }));
    },
    onError: showApiError,
    onSettled: refresh,
  });

  // ✎ access-gaps AC-19: the issuer is disabled — re-binding in one action (the server writes an audit event).
  const reassignIssuer = useMutation({
    meta: handled,
    mutationFn: (a: EditAssignment) => reassignEditAssignmentIssuer(documentId, a.id),
    onSuccess: (_, a) => {
      done(t('editAssign.done.issuerReassigned', { slice: sliceLabel(a.slice, periodName) }));
    },
    onError: showApiError,
    onSettled: refresh,
  });

  const repeat = useMutation({
    meta: handled,
    mutationFn: (a: EditAssignment) => {
      const next = nextMonthSlice(a.slice);
      if (next === null) throw new Error('no next slice');

      return copyEditAssignment(documentId, { fromSlice: a.slice, toSlices: [next] });
    },
    onSuccess: (_, a) => done(t('editAssign.done.repeated', { month: formatMonthName((nextMonthSlice(a.slice)?.monthNumber ?? 1)) })),
    onError: showApiError,
    onSettled: refresh,
  });

  /**
   * D-443: a document participant — upsert by (slice, level): an existing participant of the same level on the same scope
   * gets one more executor (the composition is a set, the existing one's `baseVersion`), otherwise — a new one.
   */
  const grant = useMutation({
    meta: handled,
    mutationFn: (choice: ParticipantChoice) => {
      const slice = makeSlice({ sheetCode: choice.sheetCode, tableCode: choice.tableCode });
      const existing = assignments.find((a) => sameSlice(a.slice, slice) && levelOf(a) === choice.level);
      const recipients = [...new Set([...(existing?.recipients.map((r) => r.userId) ?? []), choice.user.userId])];

      return upsertEditAssignment(documentId, {
        slice,
        recipientUserIds: recipients,
        isExclusive: false,
        level: choice.level,
        ...(existing === undefined ? {} : { baseVersion: existing.version }),
      });
    },
    onSuccess: (_, choice) => {
      setParticipantOpen(false);
      done(t('editAssign.done.granted', { name: choice.user.displayName }));
    },
    onSettled: refresh,
  });

  /** D-443: owner transfer; the document card is re-read (the owner and the manage right changed). */
  const transfer = useMutation({
    meta: handled,
    mutationFn: (newOwnerUserId: number) => transferDocumentOwner(documentId, newOwnerUserId),
    onSuccess: async (owner) => {
      setOwnerOpen(false);
      done(t('editAssign.done.ownerTransferred', { name: owner.ownerDisplayName }));
      await queryClient.invalidateQueries({ queryKey: ['document', documentId] });
    },
    onSettled: refresh,
  });

  /** Applying the wizard: the set (if needed) → one POST (upsert) per month; stops at the first refusal. */
  const apply = useMutation({
    meta: handled,
    mutationFn: async (d: AssignWizardData) => {
      const users = resolveUsers(d, sets.data ?? []);
      let appliedSetId = d.setId === null ? undefined : Number(d.setId);

      if (d.saveAsSet && d.setName.trim() !== '') {
        const created = await createEditorSet({ name: d.setName.trim(), memberUserIds: users.map((u) => u.userId) });
        appliedSetId = created.id;
      }

      for (const month of d.months) {
        const slice = makeSlice({ monthNumber: month, sheetCode: d.sheetCode });
        const existing = assignments.find((a) => sameSlice(a.slice, slice) && isHandoff(a));

        await upsertEditAssignment(documentId, {
          slice,
          recipientUserIds: users.map((u) => u.userId),
          isExclusive: !d.alsoOthers,
          ...(d.note.trim() === '' ? {} : { note: d.note.trim() }),
          ...(appliedSetId === undefined ? {} : { appliedSetId }),
          ...(existing === undefined ? {} : { baseVersion: existing.version }),
        });
      }
    },
    onSettled: refresh,
  });

  const openWizard = (next: AssignWizardData): void => {
    setSeed(next);
    setDialog(WizardDialogId);
  };

  const actions: MatrixActions = {
    onValidate: (a: EditAssignment) => setValidating(a),
    onReturn: (a: EditAssignment) => setReturning(a),
    onRemove: (a: EditAssignment) => setRemoving(a),
    onReassignIssuer: (a: EditAssignment) => reassignIssuer.mutate(a),
    onRepeat: (a: EditAssignment) => repeat.mutate(a),
    onEdit: (a: EditAssignment) =>
      openWizard({
        ...emptyAssignData,
        months: a.slice.monthNumber == null ? [] : [a.slice.monthNumber],
        sheetCode: a.slice.sheetCode ?? null,
        users: a.recipients.map((r) => ({ userId: r.userId, displayName: r.displayName })),
        note: a.note ?? '',
        alsoOthers: !a.isExclusive,
      }),
  };

  // ✎ P-1129-ACCESS: a superuser approves and returns, but neither issues nor removes handovers (R5) — only these two actions.
  const reviewActions: MatrixActions = { onValidate: actions.onValidate, onReturn: actions.onReturn };

  // ⛔ Esc over a nested window closes ONLY it: Mantine `Modal` and `Drawer` both listen to `keydown` on
  // `window`, and without this one key in the wizard called both `setDialog(null)` and `setPanel(null)` — the drawer
  // disappeared together with the wizard (e2e `editAssignments.spec.ts`, «Cancel, X and Esc»). Before, `useUrlState`
  // itself hid this: the second setter in the same tick built the URL from the old snapshot and rolled back the first.
  const nestedOpen =
    (opened && dialog === WizardDialogId) ||
    participantOpen ||
    ownerOpen ||
    validating !== null ||
    returning !== null ||
    removing !== null;

  return (
    <>
      <DetailDrawer
        panelId={EditAssignmentsPanelId}
        title={t('editAssign.title')}
        closeLabel={t('editAssign.close')}
        closeOnEscape={!nestedOpen}
        size="xl"
        footer={
          data?.canManage === true && !simulating ? (
            <Group gap="sm">
              <Button onClick={() => openWizard(emptyAssignData)} data-autofocus>
                {t('editAssign.assign')}
              </Button>
              <Button variant="default" ref={participantTrigger} onClick={() => setParticipantOpen(true)} data-testid="add-participant">
                {t('editAssign.addParticipant')}
              </Button>
            </Group>
          ) : undefined
        }
      >
        <AsyncBoundary<EditAssignmentsList>
          isPending={query.isPending}
          error={query.error}
          data={data}
          onRetry={() => void query.refetch()}
          isEmpty={(d) => d.assignments.length === 0}
          emptyTitle={t('editAssign.empty')}
          emptyHint={t('editAssign.emptyHint')}
        >
          {(d) => (
            <Stack gap="md">
              <Text size="sm" c="dimmed">
                {t('editAssign.hint')}
              </Text>
              <Group gap="sm">
                <Text size="sm">{t('editAssign.owner', { name: d.ownerDisplayName })}</Text>
                {(d.canTransferOwner || d.canManage) && !simulating ? (
                  <Button size="xs" variant="subtle" onClick={() => setOwnerOpen(true)} data-testid="transfer-owner">
                    {t('editAssign.owner.transfer')}
                  </Button>
                ) : null}
              </Group>
              {awaiting > 0 ? (
                <Text size="sm" fw={500} data-testid="edit-assignments-awaiting">
                  {t('editAssign.awaiting', { count: awaiting })}
                </Text>
              ) : null}
              <Group justify="space-between">
                <SegmentedControl
                  value={view}
                  onChange={(value) => setView(value as MatrixView)}
                  aria-label={t('editAssign.view')}
                  data={[
                    { value: 'months', label: t('editAssign.view.months') },
                    { value: 'people', label: t('editAssign.view.people') },
                  ]}
                />
              </Group>
              <AssignmentsMatrix
                view={view}
                assignments={d.assignments}
                actions={simulating ? undefined : d.canManage ? actions : d.canReview ? reviewActions : undefined}
                me={session.data?.userId ?? null}
              />
            </Stack>
          )}
        </AsyncBoundary>
        {/* Action result for the screen reader — a polite live region, not only a toast. */}
        <div role="status" aria-live="polite" data-testid="edit-assignments-live" style={{ minHeight: 0 }}>
          {announce}
        </div>
      </DetailDrawer>

      {opened && dialog === WizardDialogId ? (
        <AssignWizard
          documentId={documentId}
          sheets={sheets}
          initialData={seed}
          takenMonths={assignments.flatMap((a) => (a.slice.monthNumber == null ? [] : [a.slice.monthNumber]))}
          isApplying={apply.isPending}
          onClose={() => setDialog(null)}
          onApply={(d, api) =>
            apply.mutate(d, {
              onSuccess: () => {
                done(t('editAssign.done.assigned', { count: d.months.length }));
                api.close();
              },
              onError: (error) => {
                const shown = problemText(error);
                api.fail(shown.detail ?? shown.title);
              },
            })
          }
        />
      ) : null}

      {participantOpen ? (
        <ParticipantModal
          opened
          documentId={documentId}
          sheets={sheets}
          isPending={grant.isPending}
          error={grant.error}
          onSubmit={(choice) => grant.mutate(choice)}
          onClose={() => {
            setParticipantOpen(false);
            grant.reset();
          }}
        />
      ) : null}

      {ownerOpen ? (
        <OwnerTransferModal
          opened
          documentId={documentId}
          isPending={transfer.isPending}
          error={transfer.error}
          onSubmit={(user) => transfer.mutate(user.userId)}
          onClose={() => {
            setOwnerOpen(false);
            transfer.reset();
          }}
        />
      ) : null}

      <ConfirmModal
        opened={validating !== null}
        title={t('editAssign.validateTitle', { slice: validating === null ? '' : sliceLabel(validating.slice, periodName) })}
        text={t('editAssign.validateText')}
        consequences={[t('editAssign.validateConsequence')]}
        verb={t('editAssign.validate')}
        danger={false}
        isPending={validate.isPending}
        onConfirm={() => {
          if (validating !== null) validate.mutate(validating);
        }}
        onClose={() => setValidating(null)}
      />

      <ReasonModal
        opened={returning !== null}
        title={t('editAssign.returnTitle', { slice: returning === null ? '' : sliceLabel(returning.slice, periodName) })}
        label={t('editAssign.returnReason')}
        description={t('editAssign.returnHint', {
          names: returning === null ? '' : returnableNames(returning),
          max: ReturnReasonMaxLength,
        })}
        confirmLabel={t('editAssign.returnConfirm')}
        minLength={1}
        maxLength={ReturnReasonMaxLength}
        isPending={giveBack.isPending}
        onConfirm={(reason) => {
          if (returning !== null) giveBack.mutate({ a: returning, reason });
        }}
        onClose={() => setReturning(null)}
      />

      <ConfirmModal
        opened={removing !== null}
        title={t('editAssign.removeTitle', { slice: removing === null ? '' : sliceLabel(removing.slice, periodName) })}
        text={t('editAssign.removeText')}
        verb={t('editAssign.remove')}
        isPending={remove.isPending}
        onConfirm={() => {
          if (removing !== null) remove.mutate(removing);
        }}
        onClose={() => setRemoving(null)}
      />
    </>
  );
}
