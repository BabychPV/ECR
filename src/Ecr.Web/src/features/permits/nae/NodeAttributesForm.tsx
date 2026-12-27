import { useEffect, useRef, useState, type JSX } from 'react';
import { Anchor, Button, Fieldset, Group, Skeleton, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ReadersQuestionAlert } from '@/features/registries/readers/ReadersQuestionAlert';
import { useSaveWithReaders } from '@/features/registries/readers/useSaveWithReaders';
import { invalidateRegistryTree } from '@/features/registries/tree/useRegistryTree';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showApiError, showDone } from '@/shared/ui/notify';
import type { TreeNode } from '@/shared/ui/TreeEditor';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import {
  EmptyNodeForm,
  NaeAreaField,
  NaeCodeField,
  buildNodeBody,
  fieldsForLevel,
  formOfDetail,
  hasProblems,
  isServerField,
  serverFieldProblem,
  serverKeyHolder,
  serverNaeCodeHolder,
  showsServerField,
  targetLevelCode,
  validateNode,
  type NaeCodeHolder,
  type NodeDetail,
  type NodeFormProblems,
  type NodeFormState,
  type NodeFormTarget,
  type ServerFieldProblem,
} from './nodeAttributes';
import { AreaSelect } from './AreaSelect';

type EntryIdResponse = components['schemas']['RegistryEntryIdResponse'];
type RegistryField = components['schemas']['RegistryFieldDto'];

export interface NodeAttributesFormProps {
  readonly registryCode: string;
  readonly registryId: number;
  /** The record code is issued by the system (`CodeMode = Auto`): a new node has no code field, when editing it is only shown. */
  readonly codeAutomatic: boolean;
  readonly fields: readonly RegistryField[];
  readonly target: NodeFormTarget;
  /** Path to the parent (for the "where it is added" label); empty - the root. */
  readonly parentPath?: readonly TreeNode[];
  /** No write right: the fields are visible but cannot be changed, no "Save". */
  readonly readOnly: boolean;
  /** Saved; `id` - the record (to select in the tree after creation). */
  readonly onSaved: (id: number) => void;
  readonly onCancel?: (() => void) | undefined;
  /** "Open node" from the "NAE number is taken" failure: the holder of the number. Without it the link is not shown. */
  readonly onOpenNode?: ((id: number) => void) | undefined;
}

/** Fields on which the identity of the NAE number depends: the number itself and the region/district codes (cascade to the sources under the node). */
function ownsNaeIdentity(field: RegistryField): boolean {
  return field.code === NaeCodeField || field.code === 'RegionCode' || field.code === 'AreaCode';
}

/** Key of `GET …/entries/{id}` - under the `entries(code)` prefix, so it is invalidated together with the list and the tree. */
function detailKey(code: string, id: number): readonly unknown[] {
  return [...queryKeys.registries.entries(code), 'detail', id] as const;
}

function detailPath(code: string, id: number): string {
  return `/api/v1/registries/${encodeURIComponent(code)}/entries/${String(id)}`;
}

/**
 * NAE structure node form by node TYPE (registry level, 03.11): code, name in three languages (English required) and
 * the reference fields that belong to exactly this level or to all levels. Fields maintained by the server (region and district - from ancestors,
 * AF path - from loading) are shown as text, not as an input field.
 * Creation - under a parent at the given level ("Add child" button), editing - of the selected node.
 *
 * ⛔ One endpoint for creation and editing (`POST …/entries`, `id: null` - creation): the level and parent go in the body,
 * the level order and NAE number uniqueness are checked by the server, and its failure is not lost - next to the field or as a notification.
 */
export function NodeAttributesForm(props: NodeAttributesFormProps): JSX.Element {
  const { target, registryCode } = props;
  const detail = useQuery({
    queryKey: detailKey(registryCode, target.mode === 'edit' ? Number(target.node.id) : 0),
    queryFn: () => apiFetch<NodeDetail>(detailPath(registryCode, target.mode === 'edit' ? Number(target.node.id) : 0)),
    enabled: target.mode === 'edit',
    // ⚠ The form takes its state from the response once on mount: a response cached from a past opening would substitute
    // what no longer exists.
    gcTime: 0,
  });
  const pending = usePendingLoading(detail.isPending && target.mode === 'edit');

  if (target.mode === 'create') {
    return <Form {...props} initial={EmptyNodeForm} initialVersion={null} parentEntryId={target.parent === null ? null : Number(target.parent.id)} />;
  }

  if (detail.error !== null && detail.error !== undefined) {
    return <ErrorAlert error={detail.error} onRetry={() => void detail.refetch()} />;
  }

  if (detail.data === undefined) {
    return pending ? <Skeleton height={160} radius="sm" data-nae-form="pending" /> : <div aria-busy="true" data-nae-form="pending" />;
  }

  return <Form {...props} initial={formOfDetail(detail.data)} initialVersion={detail.data.version ?? null} parentEntryId={detail.data.parentEntryId} />;
}

function Form({
  registryCode,
  registryId,
  codeAutomatic,
  fields,
  target,
  parentPath = [],
  readOnly,
  onSaved,
  onCancel,
  onOpenNode,
  initial,
  initialVersion,
  parentEntryId,
}: NodeAttributesFormProps & {
  readonly initial: NodeFormState;
  readonly initialVersion: string | null;
  readonly parentEntryId: number | null;
}): JSX.Element {
  const queryClient = useQueryClient();
  // Base state: what is saved on the server. After saving an edit it is taken from the server response anew, because the server
  // normalizes values (number `36_pod` -> `0036_pod`) and derives the region and district.
  const [baseline, setBaseline] = useState<NodeFormState>(initial);
  // D01: the version of `baseline`, not of the last read: a read behind an open form is not what the person sees.
  const [version, setVersion] = useState(initialVersion);
  const [code, setCode] = useState(initial.code);
  const [display, setDisplay] = useState<LocalizedValue>({ ...initial.display });
  const [values, setValues] = useState<Record<string, string>>({ ...initial.values });
  const [tried, setTried] = useState(false);
  const [serverProblem, setServerProblem] = useState<ServerFieldProblem | null>(null);
  const [holder, setHolder] = useState<string | null>(null);
  const [naeHolder, setNaeHolder] = useState<NaeCodeHolder | null>(null);

  // Fields of its own type: some are entered by the person, others maintained by the server.
  const levelFields = fieldsForLevel(fields, targetLevelCode(target));
  const levelCode = targetLevelCode(target);
  const inputFields = levelFields.filter((field) => !isServerField(field, levelCode));
  const serverFields = levelFields.filter(
    (field) =>
      isServerField(field, levelCode) &&
      showsServerField(field, levelCode) &&
      (field.isRetired !== true || (baseline.values[field.code] ?? '') !== ''),
  );

  const current: NodeFormState = { code, display, values };
  const problems: NodeFormProblems = validateNode(inputFields, current, codeAutomatic);
  const dirty = JSON.stringify(current) !== JSON.stringify(baseline);
  const dirtyRef = useRef(dirty);
  dirtyRef.current = dirty;

  // Unsaved attributes are not lost silently when leaving the page or closing the tab.
  useEffect(
    () => registerUnsavedSource('nae-node-form', { hasUnsaved: () => dirtyRef.current && !readOnly }),
    [readOnly],
  );

  const body = buildNodeBody({ registryId, fields: inputFields, target, parentEntryId, initial: baseline, current, codeAutomatic, version });
  const adopt = (next: NodeFormState, nextVersion: string | null): void => {
    setBaseline(next);
    setVersion(nextVersion);
    setCode(next.code);
    setDisplay({ ...next.display });
    setValues({ ...next.values });
  };

  // The record was read again behind the form (moved, changed by somebody): what nobody has typed into shows it. A typed form stays as it is,
  // and its save is refused by the version.
  const adoptRef = useRef(() => adopt(initial, initialVersion));
  adoptRef.current = () => adopt(initial, initialVersion);
  const outdated = initialVersion !== version && !dirty;
  useEffect(() => {
    if (outdated) adoptRef.current();
  }, [outdated]);

  const save = useMutation({
    mutationFn: () =>
      apiFetch<EntryIdResponse>(`/api/v1/registries/${encodeURIComponent(registryCode)}/entries`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      }),
    onSuccess: async (result) => {
      await invalidateRegistryTree(queryClient, registryCode);
      if (target.mode === 'edit') {
        // The normalized number and derived region/district - from the saved record, not from what the person entered.
        try {
          const fresh = await queryClient.fetchQuery({
            queryKey: detailKey(registryCode, Number(target.node.id)),
            queryFn: () => apiFetch<NodeDetail>(detailPath(registryCode, Number(target.node.id))),
            staleTime: 0,
          });
          adopt(formOfDetail(fresh), fresh.version ?? null);
        } catch {
          // Saved, but re-reading failed: the form stays with the entered values, the next opening will read from the server.
        }
      }
      setTried(false);
      showDone(target.mode === 'create' ? t('registries.entryCreated') : t('registries.entrySaved'));
      onSaved(result.id);
    },
    onError: (error: unknown) => {
      // A failure about a field - next to the field; the rest - a notification (the text is taken by the catalog by `messageKey`).
      setServerProblem(serverFieldProblem(error));
      setHolder(serverKeyHolder(error));
      setNaeHolder(serverNaeCodeHolder(error));
      showApiError(error);
    },
  });
  // F246: the region and area codes the server passes on to the sources below are the same fields, so they are asked about too.
  const checked = useSaveWithReaders(
    registryCode,
    target.mode === 'edit' ? Object.keys(body.values) : [],
    !readOnly && !save.isPending && !hasProblems(problems),
    () => save.mutate(),
  );
  const loading = usePendingLoading(save.isPending || checked.asking);

  const submit = (): void => {
    if (save.isPending || readOnly) return;
    setTried(true);
    if (hasProblems(problems)) return;
    setServerProblem(null);
    checked.request();
  };

  const parentLabel =
    target.mode === 'create'
      ? parentPath.length === 0
        ? t('permits.nae.form.parentRoot')
        : parentPath.map((node) => node.label).join(' › ')
      : null;

  const codeError =
    serverProblem === 'codeTaken'
      ? t('permits.nae.form.codeTaken')
      : serverProblem === 'codeAutomatic'
        ? t('permits.nae.form.codeAutomatic')
        : tried && problems.code !== undefined
          ? t('permits.nae.form.codeRequired')
          : undefined;

  const fieldError = (field: RegistryField): JSX.Element | string | undefined => {
    // A duplicate NAE number - next to the field that caused it: the number on SRC or the region/district code on REGION/AREA, whose cascade
    // to the sources under it would give a duplicate (the server changes nothing).
    if (ownsNaeIdentity(field) && serverProblem === 'naeCodeTaken' && naeHolder !== null) {
      return (
        <span data-nae-code-taken="">
          {t('permits.nae.form.naeCodeTaken', {
            naeCode: naeHolder.naeCode,
            holder: naeHolder.entryCode,
            region: naeHolder.region,
            area: naeHolder.area,
          })}{' '}
          {onOpenNode !== undefined && naeHolder.entryId !== null && (
            <Anchor component="button" type="button" size="sm" onClick={() => onOpenNode(naeHolder.entryId ?? 0)} data-nae-code-taken-open="">
              {t('permits.nae.form.naeCodeTakenOpen')}
            </Anchor>
          )}
        </span>
      );
    }

    return tried && problems.values[field.code] !== undefined ? t('permits.nae.form.fieldRequired') : undefined;
  };

  return (
    <form
      data-nae-form={target.mode}
      aria-label={target.mode === 'create' ? t('permits.nae.form.createTitle', { level: target.level.name }) : t('permits.nae.form.editTitle')}
      onSubmit={(event) => {
        event.preventDefault();
        submit();
      }}
      noValidate
    >
      <Stack gap="sm">
        <Text fw={600} size="sm">
          {target.mode === 'create' ? t('permits.nae.form.createTitle', { level: target.level.name }) : t('permits.nae.form.editTitle')}
        </Text>
        {parentLabel !== null && (
          <Text size="sm" c="dimmed" data-nae-parent="">
            {t('permits.nae.form.parent', { path: parentLabel })}
          </Text>
        )}

        <Fieldset variant="unstyled" disabled={readOnly}>
          <Stack gap="sm">
            {serverProblem === 'keyTaken' && (
              <Text size="sm" c="statusError" role="alert" data-nae-key-error="">
                {holder === null ? t('permits.nae.form.keyTaken') : t('permits.nae.form.keyTakenBy', { holder })}
              </Text>
            )}
            {!(codeAutomatic && target.mode === 'create') && (
              <TextInput
                label={t('registries.code')}
                description={codeAutomatic ? undefined : t('registries.entryCodeHint')}
                value={code}
                error={codeError}
                readOnly={codeAutomatic}
                onChange={(event) => {
                  const next = event.currentTarget.value;
                  setCode(next);
                  setServerProblem(null);
                }}
                data-autofocus={target.mode === 'create' ? true : undefined}
              />
            )}

            <LocalizedInput label={t('registries.name')} description={t('permits.nae.form.nameHint')} value={display} onChange={setDisplay} required />
            {((tried && problems.display !== undefined) || serverProblem === 'nameEnRequired') && (
              <Text size="sm" c="statusError" role="alert" data-nae-name-error="">
                {t('permits.nae.form.nameRequired')}
              </Text>
            )}

            {inputFields.map((field) => field.code === NaeAreaField ? (
              <AreaSelect
                key={field.id}
                label={localized(field.nameL10n) || field.code}
                value={values[field.code] ?? ''}
                error={fieldError(field)}
                onChange={(next) => {
                  setValues((previous) => ({ ...previous, [field.code]: next }));
                  setServerProblem(null);
                }}
                data-nae-area=""
              />
            ) : (
              <TextInput
                key={field.id}
                label={localized(field.nameL10n) || field.code}
                description={field.code === NaeCodeField ? t('permits.nae.form.naeCodeHint') : undefined}
                required={field.isRequired}
                value={values[field.code] ?? ''}
                error={fieldError(field)}
                onChange={(event) => {
                  // ⛔ `currentTarget` is nulled after the handler, and the `setValues` updater reads lazily (StrictMode).
                  const next = event.currentTarget.value;
                  setValues((previous) => ({ ...previous, [field.code]: next }));
                  if (ownsNaeIdentity(field)) setServerProblem(null);
                }}
              />
            ))}

            {serverFields.length > 0 && (
              <Stack gap="xs" data-nae-derived="">
                <Text size="xs" c="dimmed">
                  {target.mode === 'create' ? t('permits.nae.form.derivedCreate') : t('permits.nae.form.derived')}
                </Text>
                {serverFields.map((field) => (
                  <Group key={field.id} gap="xs" wrap="nowrap" data-nae-derived-field={field.code}>
                    <Text size="sm" fw={500} style={{ minWidth: '9rem' }}>
                      {localized(field.nameL10n) || field.code}
                    </Text>
                    <Text size="sm">{target.mode === 'create' ? '—' : (baseline.values[field.code] ?? '') || '—'}</Text>
                  </Group>
                ))}
              </Stack>
            )}
          </Stack>
        </Fieldset>

        <ReadersQuestionAlert question={checked.question} />

        {!readOnly && (
          <Group justify="flex-end">
            {onCancel !== undefined && (
              <Button variant="default" type="button" onClick={onCancel}>
                {t('common.cancel')}
              </Button>
            )}
            <Button type="submit" loading={loading} disabled={target.mode === 'edit' && !dirty}>
              {t('common.save')}
            </Button>
          </Group>
        )}
      </Stack>
    </form>
  );
}
