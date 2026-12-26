import { useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Button, Group, MultiSelect, Skeleton, Stack, Switch, Text, TextInput } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { serverMessage } from '@/features/registries/rc816/serverMessage';
import { language, t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { DetailDrawer, useDetailPanel } from '@/shared/ui/DetailDrawer';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import { showApiError, showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { EcrApiError } from '@/api/client';
import { typeName } from '../types/typesListModel';
import { useAllPermitTypes } from '../types/useTypes';
import { getPermitGroup, type PermitGroupDto } from './groupsApi';
import {
  GroupDescriptionMax,
  GroupErrorCodes,
  createBody,
  draftOf,
  draftProblems,
  emptyDraft,
  fieldOfMessageKey,
  groupName,
  isGroupUsed,
  messageKeyOf,
  metaChanged,
  typesBody,
  typesChanged,
  updateBody,
  NewGroupPanel,
  type GroupDraft,
  type GroupField,
} from './groupsModel';
import { focusAfterDelete, neighbourOf, rowOf } from './focusAfterDelete';
import { LocalizedTextarea } from './LocalizedTextarea';
import { useDirtyDrawerExit } from './useDirtyDrawerExit';
import { useCreateGroup, useDeleteGroup, useReplaceGroupTypes, useUpdateGroup } from './useGroups';

const FormId = 'permit-group-form';

type FieldErrors = Partial<Record<GroupField | 'description', string>>;

export interface GroupDrawerProps {
  /** The group being edited; `null` - new. */
  readonly group: PermitGroupDto | null;
  /** Right to manage groups (`Permit.EditType`, without simulation); without it the drawer is read-only. */
  readonly canEdit: boolean;
  /**
   * Whether the drawer holds something unsaved that cannot be dropped silently (`guarded`): the page asks "Discard" when the person
   * clicks a row of ANOTHER record (on a wide screen without dimming), because the drawer remounts by `key={code}`.
   */
  readonly onDirtyChange?: (dirty: boolean) => void;
  /**
   * The page asks to switch to another record while there is unsaved content here: we show the same "Discard" confirmation HERE, in
   * the drawer (a separate modal on the page ended up under the drawer and got no clicks - live e2e); the person's decision
   * returns in `onSwitchAnswer`.
   */
  readonly switchRequested?: boolean;
  readonly onSwitchAnswer?: (discard: boolean) => void;
}

/**
 * The "New / Edit group" drawer (there is no Groups screen mockup: a neutral default by analogy with the lists drawer, KIT §6.9,
 * fields - KIT §6.8). Name and description in the catalog languages, code (only on creation), activity, composition - published types.
 *
 * ⛔ The `rowVersion` token is taken when the drawer opens and is updated only after its own save or after
 * `409 ECR-PRM-4099`: a background re-read of the list does not replace it, otherwise someone else's edit would be silently overwritten.
 * ⚠ Saving an existing group - up to two requests (`PUT permit-groups/{code}` for name/description/activity and
 * `PUT …/types` for the composition); the second goes with the token the first returned.
 */
export function GroupDrawer({ group, canEdit, onDirtyChange, switchRequested = false, onSwitchAnswer }: GroupDrawerProps): JSX.Element {
  const isNew = group === null;
  const [, setPanel] = useDetailPanel();
  const panelId = isNew ? NewGroupPanel : group.code;
  const lang = language();

  const [original, setOriginal] = useState<GroupDraft>(() => (group === null ? emptyDraft() : draftOf(group)));
  const [draft, setDraft] = useState<GroupDraft>(original);
  const [rowVersion, setRowVersion] = useState(group?.rowVersion ?? '');
  const [errors, setErrors] = useState<FieldErrors>({});
  const [formError, setFormError] = useState<string | null>(null);
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const [discarding, setDiscarding] = useState(false);
  // F167: with a fast answer the confirmation leaves the page together with its button and returns the focus itself. Without a target it
  // chose the page heading, and `focusAfterDelete` then left it there as a place the person had gone to.
  const deletedNeighbour = useRef<string | null>(null);

  const create = useCreateGroup();
  const update = useUpdateGroup();
  const replace = useReplaceGroupTypes();
  const remove = useDeleteGroup();
  const busy = create.isPending || update.isPending || replace.isPending;
  const saving = usePendingLoading(busy);
  const types = useAllPermitTypes();

  // Published types to pick the composition from + types already in the group (even if not visible in the list).
  const typeOptions = useMemo(() => {
    const published = (types.data ?? []).filter((item) => item.status === 'Published');
    const options = published.map((item) => ({ value: item.code, label: typeName(item, lang) }));
    const known = new Set(options.map((option) => option.value));
    const extra = (group?.types ?? [])
      .filter((item) => !known.has(item.code))
      .map((item) => ({ value: item.code, label: groupTypeLabel(item.nameL10n, item.code, lang) }));

    return [...options, ...extra];
  }, [types.data, group, lang]);

  // The drawer is mounted already open: on a wide screen there is no focus trap, so we focus the first field ourselves.
  useEffect(() => {
    const timer = window.setTimeout(() => {
      const root = [...document.querySelectorAll<HTMLElement>('[data-panel]')].find((element) => element.getAttribute('data-panel') === panelId);
      const dialog = root?.matches('[role="dialog"]') === true ? root : (root?.querySelector<HTMLElement>('[role="dialog"]') ?? null);
      if (dialog === null || dialog.contains(document.activeElement)) return;
      const first = dialog.querySelector<HTMLElement>('input:not([disabled]):not([type="hidden"])');
      (first ?? dialog).focus({ preventScroll: true });
    }, 0);

    return () => window.clearTimeout(timer);
  }, [panelId]);

  const used = group !== null && isGroupUsed(group);
  const dirty = metaChanged(draft, original) || typesChanged(draft, original) || (isNew && draft.code !== '');
  // A type removed from the composition of a used group: values already entered in documents stay (the server checks only the changed ones).
  const compositionShrunk = !isNew && used && original.typeCodes.some((code) => !draft.typeCodes.includes(code));

  // ⛔ B145b: a drawer that already closed itself (`?panel=` removed) does not save a second time. Probe on
  // the page: between the server response and removal of the drawer from the tree the form is still in the DOM, `busy` is already `false`, the new group code is
  // in place — the second submit sent a second `POST /permit-groups` with the same body. A ref, not state: synchronous, without a re-render.
  const leaving = useRef(false);

  function close(): void {
    leaving.current = true;
    setPanel(null);
  }

  // Leaving with unsaved content - only via the "Discard" confirmation (Esc, cross, dimming and Cancel); a clean form closes at once.
  // ⛔ Not `onExitUnsaved => false` without confirmation: the input would vanish silently (defect class "Assign month").
  const guarded = canEdit && dirty && !busy;
  useDirtyDrawerExit(panelId, guarded && !confirmingDelete && !discarding && !switchRequested, () => setDiscarding(true));

  const reportDirty = useRef(onDirtyChange);
  reportDirty.current = onDirtyChange;
  useEffect(() => {
    reportDirty.current?.(guarded);

    return () => reportDirty.current?.(false);
  }, [guarded]);

  function requestClose(): void {
    if (guarded) setDiscarding(true);
    else close();
  }

  function change(next: Partial<GroupDraft>, field?: GroupField | 'description'): void {
    // B145b: an edit after closing is possible only in a drawer reopened before removal from the tree — it saves again.
    leaving.current = false;
    setDraft((current) => ({ ...current, ...next }));
    if (field !== undefined) setErrors((current) => ({ ...current, [field]: undefined }));
    setFormError(null);
  }

  /** Server refusal: the field with `messageKey`, otherwise a strip in the form; concurrency and "no group" - separately. */
  async function fail(error: unknown): Promise<void> {
    const info = messageKeyOf(error);
    const code = error instanceof EcrApiError ? error.problem.errorCode : '';

    if (code === GroupErrorCodes.conflict && group !== null) {
      // Someone changed the group: show the reason and pull the fresh state (token + fields); the person repeats the edit.
      showApiError(error);
      try {
        const fresh = await getPermitGroup(group.code);
        const next = draftOf(fresh);
        setOriginal(next);
        setDraft(next);
        setRowVersion(fresh.rowVersion);
        setErrors({});
        setFormError(t('permits.groups.drawer.conflict'));
      } catch (readError) {
        showApiError(readError);
      }

      return;
    }

    if (code === GroupErrorCodes.notFound) {
      showApiError(error);
      close();

      return;
    }

    const field = info === null ? null : fieldOfMessageKey(info.key);
    if (info !== null && field !== null) {
      setErrors((current) => ({ ...current, [field]: serverMessage(info.key, info.params) }));

      return;
    }

    const shown = problemText(error);
    if (shown.detail !== null) setFormError(shown.detail);
    else showApiError(error);
  }

  async function submit(): Promise<void> {
    if (!canEdit || busy || leaving.current) return;

    const problems = draftProblems(draft, isNew);
    setErrors(problems);
    setFormError(null);
    if (Object.keys(problems).length > 0) return;

    try {
      if (group === null) {
        await create.mutateAsync(createBody(draft));
        showDone(t('permits.groups.drawer.created', { name: groupName({ code: draft.code, nameL10n: draft.name }, lang) }));
        close();

        return;
      }

      if (!metaChanged(draft, original) && !typesChanged(draft, original)) {
        close();

        return;
      }

      let version = rowVersion;
      if (metaChanged(draft, original)) {
        const saved = await update.mutateAsync({ code: group.code, body: updateBody(draft, version) });
        version = saved.rowVersion;
        setRowVersion(version);
        setOriginal((current) => ({ ...current, name: draft.name, description: draft.description, isActive: draft.isActive }));
      }
      if (typesChanged(draft, original)) {
        const saved = await replace.mutateAsync({ code: group.code, body: typesBody(draft, version) });
        setRowVersion(saved.rowVersion);
      }

      showDone(t('permits.groups.drawer.saved', { name: groupName({ code: group.code, nameL10n: draft.name }, lang) }));
      close();
    } catch (error) {
      await fail(error);
    }
  }

  function confirmDelete(): void {
    if (group === null) return;
    // Take the neighbour BEFORE the request: after deleting the row it is no longer in the list.
    const neighbour = neighbourOf(group.code);
    deletedNeighbour.current = neighbour;
    remove.mutate(group.code, {
      onSuccess: () => {
        setConfirmingDelete(false);
        showDone(t('permits.groups.drawer.deleted', { name: groupName(group, lang) }));
        close();
        // The opener row disappeared: without this focus fell to BODY (AU13 P3).
        focusAfterDelete(group.code, neighbour);
      },
      onError: (error) => {
        setConfirmingDelete(false);
        // `409 ECR-PRM-4098` (in use) and the rest: a human message by `messageKey`; the list is re-read by the hook.
        showApiError(error);
      },
    });
  }

  const title = isNew ? t('permits.groups.drawer.newTitle') : groupName({ code: group.code, nameL10n: draft.name }, lang);
  const readOnly = !canEdit;

  return (
    <DetailDrawer
      panelId={panelId}
      title={title}
      subtitle={isNew ? undefined : group.code}
      closeLabel={t('permits.groups.drawer.close')}
      size="lg"
      // Esc in the delete confirmation closes only it (both Modals listen to keydown on window).
      // With unsaved content Esc is handled by `useDirtyDrawerExit` (confirmation), not the drawer.
      closeOnEscape={!confirmingDelete && !guarded}
      footer={
        canEdit ? (
          <Group justify="space-between" gap="xs" w="100%" wrap="nowrap">
            {!isNew && !used ? (
              <Button variant="outline" color="statusError" data-group-delete="" onClick={() => setConfirmingDelete(true)}>
                {t('permits.groups.drawer.delete')}
              </Button>
            ) : (
              <span />
            )}
            <Group gap="xs" wrap="nowrap">
              <Button variant="default" onClick={requestClose}>
                {t('permits.groups.drawer.cancel')}
              </Button>
              <Button type="submit" form={FormId} loading={saving} disabled={!isNew && !dirty}>
                {isNew ? t('permits.groups.drawer.create') : t('permits.groups.drawer.save')}
              </Button>
            </Group>
          </Group>
        ) : undefined
      }
    >
      <form
        id={FormId}
        noValidate
        onSubmit={(event) => {
          event.preventDefault();
          void submit();
        }}
      >
        <Stack gap="md" data-group-drawer={isNew ? 'new' : 'edit'}>
          {readOnly && <Text size="sm" c="dimmed">{t('permits.groups.drawer.readOnly')}</Text>}
          {formError !== null && <Banner tone="danger" text={formError} />}

          <TextInput
            label={t('permits.groups.field.code')}
            description={isNew ? t('permits.groups.field.codeHint') : undefined}
            value={draft.code}
            disabled={!isNew || readOnly}
            required={isNew}
            maxLength={59}
            error={errors.code}
            onChange={(event) => change({ code: event.currentTarget.value }, 'code')}
            data-group-field="code"
          />

          <Stack gap="xs" data-group-field="name">
            <LocalizedInput
              label={t('permits.groups.field.name')}
              description={t('permits.groups.field.nameHint')}
              required
              value={draft.name}
              onChange={(name) => change({ name }, 'name')}
            />
            {errors.name !== undefined && (
              <Text size="xs" c="statusError" role="alert">
                {errors.name}
              </Text>
            )}
          </Stack>

          <LocalizedTextarea
            label={t('permits.groups.field.description')}
            description={t('permits.groups.field.descriptionHint')}
            value={draft.description}
            maxLength={GroupDescriptionMax}
            disabled={readOnly}
            error={errors.description}
            onChange={(description) => change({ description }, 'description')}
          />

          <Switch
            label={t('permits.groups.field.active')}
            description={t('permits.groups.field.activeHint')}
            checked={draft.isActive}
            disabled={readOnly}
            onChange={(event) => change({ isActive: event.currentTarget.checked })}
            data-group-field="active"
          />

          {types.error !== null && <ErrorAlert error={types.error} onRetry={() => void types.refetch()} />}
          {types.error === null && types.isPending && <Skeleton height={60} radius="sm" data-group-types="pending" />}
          {types.error === null && !types.isPending && (
            <MultiSelect
              label={t('permits.groups.field.types')}
              description={t('permits.groups.field.typesHint')}
              data={typeOptions}
              value={[...draft.typeCodes]}
              searchable
              disabled={readOnly}
              nothingFoundMessage={t('permits.groups.field.typesEmpty')}
              error={errors.types}
              onChange={(typeCodes) => change({ typeCodes }, 'types')}
              data-group-field="types"
            />
          )}

          {used && group !== null && (
            <Text size="sm" c="dimmed" data-group-used="">
              {t('permits.groups.drawer.usedNote', { templates: String(group.usedInTemplates), columns: String(group.usedInColumns) })}
            </Text>
          )}
          {compositionShrunk && (
            <Text size="sm" c="dimmed">
              {t('permits.groups.drawer.shrinkNote')}
            </Text>
          )}
        </Stack>
      </form>

      <ConfirmModal
        opened={discarding || switchRequested}
        title={t('permits.groups.drawer.discardTitle')}
        text={t('permits.groups.drawer.discardText')}
        verb={t('permits.groups.drawer.discardVerb')}
        cancelLabel={t('permits.groups.drawer.keepEditing')}
        onConfirm={() => {
          setDiscarding(false);
          if (switchRequested) onSwitchAnswer?.(true);
          else close();
        }}
        onClose={() => {
          setDiscarding(false);
          if (switchRequested) onSwitchAnswer?.(false);
        }}
      />

      {!isNew && (
        <ConfirmModal
          opened={confirmingDelete}
          title={t('permits.groups.drawer.deleteTitle', { name: groupName({ code: group.code, nameL10n: draft.name }, lang) })}
          text={t('permits.groups.drawer.deleteText')}
          verb={t('permits.groups.drawer.deleteVerb')}
          isPending={remove.isPending}
          onConfirm={confirmDelete}
          onClose={() => setConfirmingDelete(false)}
          returnFocusTo={() => (deletedNeighbour.current === null ? null : rowOf(deletedNeighbour.current))}
        />
      )}
    </DetailDrawer>
  );
}

function groupTypeLabel(nameL10n: Readonly<Record<string, string>>, code: string, lang: string): string {
  const name = nameL10n[lang] ?? nameL10n['en'] ?? Object.values(nameL10n)[0] ?? '';

  return name === '' ? code : name;
}
