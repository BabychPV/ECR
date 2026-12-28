import { Suspense, useEffect, useState, type JSX } from 'react';
import { Button, Group, Skeleton, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { SaveRegistryDefinitionDto } from '@/api/types';
import { DisabledReason } from '@/features/common/DisabledReason';
import { formatDateTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { FieldRow, FieldRowActions } from '@/shared/ui/FieldRow';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';
import { showDone } from '@/shared/ui/notify';
import {
  discardRegistryDraft,
  draftConflictOf,
  getRegistryDraft,
  publishRegistryDefinition,
  registryDraftKey,
  saveAndPublishRegistryDefinition,
  saveRegistryDraft,
  type DraftConflict,
} from './registryDraft';
import { usePendingLoading } from '@/features/common/usePendingLoading';

const loadConfirmModal = () => import('@/shared/ui/ConfirmModal');
const ConfirmModal = lazyPart(async () => ({ default: (await loadConfirmModal()).ConfirmModal }), DialogNotLoaded);

/** Body of `PUT …/definition/draft`: the form state, reason and the draft version. */
export type SaveRegistryDraftBody = Parameters<typeof saveRegistryDraft>[1];

/** What the form of the description waits for: any change at all, a field or rule filled in, or the reason. */
export type DraftWaitsFor = 'unchanged' | 'incomplete' | 'reason';

function waitingText(waitsFor: DraftWaitsFor): string {
  switch (waitsFor) {
    case 'unchanged':
      return t('registries.saveOff.unchanged');
    case 'incomplete':
      return t('registries.saveOff.incomplete');
    case 'reason':
      return t('registries.saveOff.reason');
  }
}

/**
 * Registry description draft and publication (`BE-24` step 2).
 *
 * ⛔ Saving and publishing are TWO actions, not one button with a confirmation.
 * The rights for them differ (`Registry.EditDefinition` vs `Registry.Publish`), and
 * that is the point of the step: whoever understands the registry can describe a change, and
 * whoever answers for the consequences for already stored entries can release it into effect.
 * One "save and publish" button would merge two decisions into one and
 * hand both to someone who has only the first right.
 *
 * ⛔ The direct `PUT …/definition` is NOT called from here. It stayed on the server,
 * but now requires both rights at once — i.e. it is "save and publish
 * at once", a separate, deliberate path. The constructor goes through the draft.
 */
export function RegistryDraftPanel({
  code,
  definitionVersion,
  request,
  waitingFor = 'incomplete',
  saveBlocked = null,
  reason,
  onReasonChange,
  onSaved,
}: {
  readonly code: string;

  /**
   * The description version FROM WHICH the page form was built (`definition.definitionVersion`).
   *
   * ⛔ L9-36: goes into `If-Match` of both the draft save and the direct "save and publish". The version from the
   * DRAFT response (`state.data.definitionVersion`) is not suitable here: it is re-read after
   * every save and may be newer than the one the form was seeded from — then the server would not see
   * that the description was changed bypassing the form.
   */
  readonly definitionVersion: number;

  /** The full form state; `null` — the form is not ready to save yet. */
  readonly request: SaveRegistryDefinitionDto | null;

  /** What the form still waits for while `request` is `null`. */
  readonly waitingFor?: DraftWaitsFor;

  /** Why nothing may be saved or published now although the form is ready, and what to do; `null` - nothing stands in the way. */
  readonly saveBlocked?: string | null;

  readonly reason: string;
  readonly onReasonChange: (value: string) => void;

  /**
   * The draft was saved — the body that went to the server and the version the server returned; called
   * BEFORE the draft is re-read.
   *
   * ⛔ L9-39: the re-read draft seeds the page form, and the person could keep editing while the
   * request was in flight. The page compares what was sent with the current form and does not overwrite newer edits —
   * but only when exactly what was saved is re-read (the same version), not a newer draft of a neighbour.
   */
  readonly onSaved?: (sent: SaveRegistryDraftBody, savedRowVersion: string) => void;
}): JSX.Element {
  const session = useSession();
  const queryClient = useQueryClient();

  const mayEdit = can(session.data, 'Registry.EditDefinition');
  useEffect(() => preloadPart(loadConfirmModal), []);

  // ⛔ A separate right, not `mayEdit`: the server checks exactly `Registry.Publish`
  // (`PublishRegistryDefinitionHandler.Permission`), and a button shown by the
  // right to edit would lead an editor without the publish right to a known `403`.
  const mayPublish = can(session.data, 'Registry.Publish');

  const state = useQuery({
    queryKey: registryDraftKey(code),
    queryFn: () => getRegistryDraft(code),

    // ⚠ The same decision as for the description: the response seeds the FORM, and
    // a re-read on focus return would erase an unfinished rule.
    refetchOnWindowFocus: false,
    staleTime: Number.POSITIVE_INFINITY,
  });

  const draft = state.data?.draft ?? null;
  const rowVersion = draft?.rowVersion ?? null;

  const [confirm, setConfirm] = useState<'publish' | 'discard' | 'saveAndPublish' | null>(null);

  const reload = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: registryDraftKey(code) });
  };

  const save = useMutation({
    meta: { handled: true },
    mutationFn: (body: SaveRegistryDraftBody) => saveRegistryDraft(code, body, definitionVersion),
    onSuccess: async (saved, body) => {
      onSaved?.(body, saved.rowVersion);
      await reload();
      showDone(t('registries.draftSaved'));
    },
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const saveLoading = usePendingLoading(save.isPending);

  const publish = useMutation({
    meta: { handled: true },
    mutationFn: () => publishRegistryDefinition(code, rowVersion ?? ''),
    onSettled: () => setConfirm(null),
    onSuccess: async (result) => {
      // ⛔ Together with the description — the HISTORY too: publication writes to the structural change
      // log, and leaving the history tab on the old cache would show
      // a version that no longer exists next to an entry that does not exist yet.
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.definition(code) });
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.history(code) });
      await reload();
      showDone(t('registries.definitionPublished', { version: result.definitionVersion }));
    },
  });

  const publishLoading = usePendingLoading(publish.isPending);

  /**
   * The direct `PUT …/definition` — "save and publish at once".
   *
   * ⛔ The button is present only when there is NO draft. Next to an existing
   * draft this action would be a trap: it would raise the description version bypassing the
   * draft, and the draft would silently become unpublishable (`definitionDraftStale`) —
   * i.e. the "fast path" would break work someone has already saved.
   */
  const saveAndPublish = useMutation({
    meta: { handled: true },
    // ⛔ `If-Match` — the version of the description the FORM was built from (L9-36), not from the draft response.
    mutationFn: () =>
      saveAndPublishRegistryDefinition(code, {
        fields: request?.fields ?? [],
        rules: request?.rules ?? [],
        reason: request?.reason ?? '',
      }, definitionVersion),
    onSettled: () => setConfirm(null),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.definition(code) });
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.history(code) });
      await reload();
      showDone(t('registries.definitionPublished', { version: result.definitionVersion }));
    },
  });

  const saveAndPublishLoading = usePendingLoading(saveAndPublish.isPending);

  const discard = useMutation({
    meta: { handled: true },
    mutationFn: () => discardRegistryDraft(code, rowVersion ?? ''),
    onSettled: () => setConfirm(null),
    onSuccess: async () => {
      await reload();
      showDone(t('registries.draftDiscarded'));
    },
  });

  const discardLoading = usePendingLoading(discard.isPending);

  const failures = [save.error, publish.error, discard.error, saveAndPublish.error];
  const conflict = failures.map(draftConflictOf).find((item) => item !== null) ?? null;
  const general = failures.find((error) => error !== null && draftConflictOf(error) === null) ?? null;

  /*
   * ⛔ We send nothing on top of an unresolved version conflict: the same version
   * would give the same refusal. `stale` is NOT included — there the draft version
   * is correct, the published description diverged, and the decision "publish despite this
   * or re-save first" belongs to the person, not the form.
   */
  const inConflict = conflict !== null && conflict.kind !== 'stale';

  // C10: why a button is off and what to do; a button that is off stays in the tab order and says it.
  const conflictOff = inConflict ? t('registries.saveOff.conflict', { action: t('registries.reloadDraft') }) : null;
  const saveOff = conflictOff ?? saveBlocked ?? (request === null ? waitingText(waitingFor) : null);

  const takeCurrent = (): void => {
    save.reset();
    publish.reset();
    discard.reset();
    saveAndPublish.reset();
    void reload();

    // ⛔ L9-36: for ANY conflict, not only `definitionChanged`. A neighbour's draft (`changed`),
    // its disappearance (`missing`) or a version mismatch (`stale`) is caused by a publication that also changed the
    // description itself; without re-reading it the next `If-Match` would carry the old version and give a refusal again.
    if (conflict !== null) {
      void queryClient.invalidateQueries({ queryKey: queryKeys.registries.definition(code) });
    }
  };

  return (
    <Stack gap="xs" mb="sm" data-registry-draft="">
      {state.isPending && <Skeleton height={32} radius="sm" data-registry-draft-pending="" />}

      {state.error !== null && (
        <ErrorAlert error={state.error} onRetry={() => void state.refetch()} />
      )}

      {draft !== null && (
        <Banner
          tone="warning"
          title={t('registries.draftPresent')}
          text={t('registries.draftPresentHint', {
            when: formatDateTime(draft.updatedAt),
            user: draft.updatedByUserId,
          })}
          testId="registry-draft-present"
        />
      )}

      {mayEdit && (
        <FieldRow>
          {/* ⛔ The reason is mandatory: a registry description changes how ALREADY
              stored entries are read, and the question "why did this field appear here" is asked
              a year later. In a draft it is stored together with the content and on
              publication goes into the log. */}
          <TextInput
            size="xs"
            miw={260}
            maw={360}
            label={t('registries.reason')}
            description={t('registries.reasonHint')}
            value={reason}
            onChange={(event) => onReasonChange(event.currentTarget.value)}
            data-draft-reason=""
          />

          <FieldRowActions size="xs">
            <DisabledReason reason={saveOff}>
              <Button
                loading={saveLoading}
                onClick={() => {
                  if (save.isPending) return;
                  save.mutate({
                    fields: request?.fields ?? [],
                    rules: request?.rules ?? [],
                    reason: request?.reason ?? '',
                    rowVersion,
                  });
                }}
                data-save-draft=""
              >
                {t('registries.saveDraft')}
              </Button>
            </DisabledReason>

            {/* ⛔ Only without a draft and only with BOTH rights — exactly what
                the direct `PUT …/definition` on the server requires. */}
            {mayPublish && draft === null && (
              <DisabledReason reason={saveOff}>
                <Button
                  variant="default"
                  loading={saveAndPublishLoading}
                  onClick={() => setConfirm('saveAndPublish')}
                  data-save-and-publish=""
                >
                  {t('registries.saveAndPublish')}
                </Button>
              </DisabledReason>
            )}

            {/* ⛔ There are no publish and cancel buttons while there is no draft:
                there is nothing to publish, nothing to cancel, and the server would answer
                `404`. A button doomed to a refusal in advance is worse than its
                absence. */}
            {draft !== null && (
              <DisabledReason reason={conflictOff}>
                <Button
                  variant="default"
                  loading={discardLoading}
                  onClick={() => setConfirm('discard')}
                  data-discard-draft=""
                >
                  {t('registries.discardDraft')}
                </Button>
              </DisabledReason>
            )}

            {mayPublish && draft !== null && (
              <DisabledReason reason={conflictOff ?? saveBlocked}>
                <Button
                  variant="default"
                  loading={publishLoading}
                  onClick={() => setConfirm('publish')}
                  data-publish-definition=""
                >
                  {t('registries.publish')}
                </Button>
              </DisabledReason>
            )}
          </FieldRowActions>
        </FieldRow>
      )}

      {mayEdit && saveBlocked !== null && <Banner tone="warning" text={saveBlocked} testId="registry-save-blocked" />}

      {conflict !== null && <DraftConflictNote code={code} conflict={conflict} onTake={takeCurrent} />}

      {general !== null && <ErrorAlert error={general} />}

      <Suspense fallback={null}>
        <ConfirmModal
          opened={confirm === 'publish'}
          title={t('registries.publishTitle', { code })}
          text={t('registries.publishConsequence')}
          verb={t('registries.publish')}
          danger={false}
          isPending={publish.isPending}
          onConfirm={() => publish.mutate()}
          onClose={() => setConfirm(null)}
        />

        <ConfirmModal
          opened={confirm === 'saveAndPublish'}
          title={t('registries.saveAndPublishTitle', { code })}
          text={t('registries.saveAndPublishConsequence')}
          verb={t('registries.saveAndPublish')}
          danger={false}
          isPending={saveAndPublish.isPending}
          onConfirm={() => saveAndPublish.mutate()}
          onClose={() => setConfirm(null)}
        />

        <ConfirmModal
          opened={confirm === 'discard'}
          title={t('registries.discardTitle', { code })}
          text={t('registries.discardConsequence')}
          verb={t('registries.discardDraft')}
          isPending={discard.isPending}
          onConfirm={() => discard.mutate()}
          onClose={() => setConfirm(null)}
        />
      </Suspense>
    </Stack>
  );
}

/**
 * The refusal text is a CATALOG string by the server's `messageKey`.
 *
 * ⚠ Not `problemText(error)`: the sentence in the refusal body is written for the server
 * side, while the catalog has the same thought in the interface language with the same
 * substitutions (`D-95`).
 *
 * @param code The registry code.
 * @param conflict The parsed refusal.
 */
function conflictText(code: string, conflict: DraftConflict): string {
  if (conflict.kind === 'stale') {
    return t('err.ECR-REG-0409.definitionDraftStale', {
      registryCode: code,
      baseVersion: conflict.baseVersion,
      currentVersion: conflict.currentVersion,
    });
  }

  if (conflict.kind === 'missing') {
    return t('err.ECR-REG-0404.definitionDraft', { registryCode: code });
  }

  if (conflict.kind === 'definitionChanged') {
    return t('err.ECR-REG-0409.definitionChanged', { registryCode: code });
  }

  return t('err.ECR-REG-0409.definitionDraftChanged', { registryCode: code });
}

/**
 * The draft refusal reason — in the server's OWN words, not "failed".
 *
 * ⛔ Each of the three states leads to a different next action, which is why they are
 * separated: `changed` and `missing` are resolved by re-reading the draft
 * (the button exists), `stale` — not (the published description diverged from the one the
 * draft is based on; the draft stays on screen, and what to do with it is
 * up to the person).
 */
function DraftConflictNote({
  code,
  conflict,
  onTake,
}: {
  readonly code: string;
  readonly conflict: DraftConflict;
  readonly onTake: () => void;
}): JSX.Element {
  return (
    <Stack gap="xs" data-registry-draft-conflict={conflict.kind}>
      <Text size="sm" c="statusError">
        {conflictText(code, conflict)}
      </Text>

      {conflict.kind !== 'stale' && (
        <Group gap="xs">
          <Button variant="default" onClick={onTake} data-take-current-draft="">
            {t('registries.reloadDraft')}
          </Button>
        </Group>
      )}
    </Stack>
  );
}
