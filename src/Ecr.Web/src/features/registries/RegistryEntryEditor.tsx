import { lazy, Suspense, useState, type JSX } from 'react';
import { Alert, Box, Button, Fieldset, Group, Modal, Skeleton, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type {
  AffectedRowsResponse,
  RegistryDefDto,
  RegistryEntryDto,
  RegistryEntryIdResponse,
  RegistryEntryUpsertDto,
  SetValidityRequest,
} from '@/api/types';
import { dataTypeLabel } from '@/features/templates/enumLabels';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showApiError, showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { t } from '@/shared/i18n';
import { RegistryExternalKeysPanel } from './RegistryExternalKeysPanel';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { isExternalRegistry, isGasCompositionRegistryCode } from './externalRegistry';
import { useSaveWithReaders } from './readers/useSaveWithReaders';
import { useSystemRegistryCodes } from './systemRegistryCodes';

// ✎ D-132: `isExternalRegistry` is in `./externalRegistry`, so the registry data page does not pull the entry editor
// into the route chunk for the sake of one check. The re-export is for existing imports.
export { isExternalRegistry };

/** A1-02: the date field is behind `import()` (`D-132`), the same technique as `DocumentHeaderPanel`. */
const DateOnlyInput = lazy(async () => ({
  default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput,
}));

/** F158: the question is rare, so it is not in the chunk of the route (`D-132`). */
const ValueReadersAlert = lazy(async () => ({
  default: (await import('@/features/registries/readers/ValueReadersAlert')).ValueReadersAlert,
}));

type RegistryEntryDetailDto = components['schemas']['RegistryEntryDetailDto'];

/** Key of `GET …/entries/{id}` — under the prefix `entries(code)`, so it is invalidated with the list. */
function registryEntryKey(
  code: string,
  entryId: number,
): readonly ['registries', 'entries', string, 'detail', number] {
  return ['registries', 'entries', code, 'detail', entryId] as const;
}

/** D14: `422 ECR-REG-4222` — an entry without a name in any language. */
export const EntryNameRequiredKey = 'err.ECR-REG-4222.entryNameRequired';

/** Whether the server refusal is "entry name is required" (shown by the name field, not by a notification). */
export function isEntryNameRequired(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === EntryNameRequiredKey;
}

/** Entry form state. */
interface EntryFormState {
  readonly code: string;
  readonly display: LocalizedValue;
  readonly values: Readonly<Record<string, string>>;
}

const EmptyForm: EntryFormState = { code: '', display: {}, values: {} };

/** Form state from a full entry (X-03, R-04). */
function entryFormOf(detail: RegistryEntryDetailDto): EntryFormState {
  const values: Record<string, string> = {};

  for (const [field, value] of Object.entries(detail.values)) {
    // ⚠ `null` from the server — the field is not filled; in the form it is an empty string.
    values[field] = (value as string | null) ?? '';
  }

  return { code: detail.code, display: { ...(detail.displayL10n.values ?? {}) }, values };
}

/**
 * Entry body: only what CHANGED relative to what the form was opened with.
 *
 * ⛔ X-03/R-04: the name carries all form languages, and a language the person DELIBERATELY erased
 * — as an empty string (the server merges the name with the existing one: a missing language stays,
 * an empty one is removed). Field values — only those that changed; an erased
 * field — `null` ("clear"). What is unchanged is not sent at all, so it is not overwritten.
 *
 * D01: `version` — the one `initial` was read with; the server refuses the save when the record has another one.
 */
export function entryBody(
  registry: RegistryDefDto,
  entry: RegistryEntryDto | null,
  initial: EntryFormState,
  current: EntryFormState,
  version: string | null = null,
): RegistryEntryUpsertDto {
  const display: Record<string, string> = { ...current.display };

  for (const language of Object.keys(initial.display)) {
    if (!(language in current.display)) display[language] = '';
  }

  const values: Record<string, string | null> = {};

  for (const field of registry.fields) {
    const before = initial.values[field.code] ?? '';
    const after = current.values[field.code] ?? '';

    if (after !== before) values[field.code] = after.trim().length === 0 ? null : after;
  }

  return {
    // ⛔ `id: null` means CREATE. The same endpoint serves both create and
    // edit: separating them would mean two paths to one code
    // uniqueness invariant.
    id: entry?.id ?? null,
    registryDefId: registry.id,
    code: current.code.trim(),
    display: { values: display },
    parentEntryId: entry?.parentEntryId ?? null,
    values,
    ...(entry === null ? {} : { baseVersion: version }),
  } as RegistryEntryUpsertDto;
}

/**
 * Creating and editing a registry entry (`FR-8.12`).
 *
 * ⛔ The action was not in the UI: the guard considered `POST /registries/{code}/entries`
 * reachable because the client READS the same address (`A7-42`). Registries are what
 * `Lookup` columns refer to; with no entry at all such columns
 * offer nothing, and a document cannot be filled in.
 *
 * ⛔ X-03/R-04 (fourth UX round, critical): editing opened from a LIST ROW —
 * where the name is in one language and there are no field values. The form put the
 * name under `en`, left the fields empty, and saving erased the name translations.
 * Now an edit waits for `GET …/entries/{id}` (all languages and values) and sends only
 * what changed (`entryBody`).
 *
 * ⚠ The form state lives in the inner `EntryForm`, which is mounted only while the
 * dialog is open: reopening (including "New entry" after saving)
 * always starts from a clean state, without a manual reset.
 */
export function RegistryEntryEditor({
  registry,
  entry,
  opened,
  onClose,
}: {
  registry: RegistryDefDto;
  entry: RegistryEntryDto | null;
  opened: boolean;
  onClose: () => void;
}): JSX.Element {
  return (
    <Modal
      opened={opened}
      onClose={onClose}
      title={entry === null ? t('registries.newEntry') : t('registries.editEntry')}
    >
      {opened &&
        (entry === null ? (
          <EntryForm registry={registry} entry={null} opened={{ ...EmptyForm, version: null }} onClose={onClose} />
        ) : (
          <ExistingEntry registry={registry} entry={entry} onClose={onClose} />
        ))}
    </Modal>
  );
}

/** Loads the entry in full and only then gives the form. */
function ExistingEntry({
  registry,
  entry,
  onClose,
}: {
  registry: RegistryDefDto;
  entry: RegistryEntryDto;
  onClose: () => void;
}): JSX.Element {
  const detail = useQuery({
    queryKey: registryEntryKey(registry.code, entry.id),
    queryFn: () =>
      apiFetch<RegistryEntryDetailDto>(
        `/api/v1/registries/${encodeURIComponent(registry.code)}/entries/${String(entry.id)}`,
      ),
    // ⚠ The form takes its state from the response once on mount — a response cached from
    // the last opening would substitute what no longer exists.
    gcTime: 0,
  });

  if (detail.error !== null) {
    return <ErrorAlert error={detail.error} onRetry={() => void detail.refetch()} />;
  }

  if (detail.isPending) {
    return <Skeleton height={160} radius="sm" data-registry-entry="pending" />;
  }

  return (
    <>
      {/* D01: the parent as it is now, not the one of the list the dialog was opened from: the save writes it. */}
      <EntryForm
        registry={registry}
        entry={{ ...entry, parentEntryId: detail.data.parentEntryId }}
        opened={{ ...entryFormOf(detail.data), version: detail.data.version ?? null }}
        onClose={onClose}
      />
      {/* S2: relations only for an EXISTING entry — a new one has no Id yet. */}
      <RegistryExternalKeysPanel registryCode={registry.code} entryId={entry.id} />
    </>
  );
}

function EntryForm({
  registry,
  entry: current,
  opened,
  onClose,
}: {
  registry: RegistryDefDto;
  entry: RegistryEntryDto | null;
  opened: EntryFormState & { readonly version: string | null };
  onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  // ⛔ D01: what the form was opened with, once. The record is read again behind an open form (return to the window), and compared with
  // that read the untouched old values would count as typed and go back over the change of another person.
  const [{ entry, initial, version }] = useState({ entry: current, initial: opened, version: opened.version });

  // D-211: External — view only; the fields and saving are inactive, the hint says where to edit.
  // D-NEW: gas composition (`STREAM`, `STREAM_CASE`, `GAS_COMPOSITION`) is written only by the "Gas composition" page — view only here too.
  const systemCodes = useSystemRegistryCodes();
  const gasComposition = isGasCompositionRegistryCode(registry.code, systemCodes.data);
  // ✎ #1242 review: the codes are still unknown (loading or the server refused) — view only too, otherwise the gas composition registry
  // would be editable for a moment (or forever, on refusal).
  const readOnly = isExternalRegistry(registry) || gasComposition || systemCodes.data === undefined;

  const [code, setCode] = useState(initial.code);
  const [display, setDisplay] = useState<LocalizedValue>(initial.display);
  const [values, setValues] = useState<Record<string, string>>({ ...initial.values });

  const upsert = useMutation({
    mutationFn: () =>
      apiFetch<RegistryEntryIdResponse>(
        `/api/v1/registries/${encodeURIComponent(registry.code)}/entries`,
        {
          method: 'POST',
          body: JSON.stringify(entryBody(registry, entry, initial, { code, display, values }, version)),
        },
      ),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.entries(registry.code) });
      onClose();
      showDone(entry === null ? t('registries.entryCreated') : t('registries.entrySaved'));
    },
    // ⛔ D14: "name is required" belongs to the name field — shown under it, without a duplicate notification.
    onError: (error) => {
      if (!isEntryNameRequired(error)) showApiError(error);
    },
  });

  // F158: before a changed value of an existing entry is saved - which formulas and scripts read it.
  const changed = entry === null ? [] : Object.keys(entryBody(registry, entry, initial, { code, display, values }).values);
  const canSave = !readOnly && code.trim().length > 0 && hasAnyText(display);
  const checked = useSaveWithReaders(registry.code, changed, canSave && !upsert.isPending, () => upsert.mutate());

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const upsertLoading = usePendingLoading(upsert.isPending || checked.asking);

  // Catalog text in the user's language (`detail` by `messageKey`); without it — the problem name.
  const nameProblem = isEntryNameRequired(upsert.error) ? problemText(upsert.error) : null;

  return (
    <>
      {(gasComposition || isExternalRegistry(registry)) && (
        <Alert color="statusWarning" mb="sm" data-registry-external="read-only">
          {gasComposition ? t('gasComposition.registryManaged') : t('registries.externalReadOnly')}
        </Alert>
      )}

      <TextInput
        label={t('registries.code')}
        description={t('registries.entryCodeHint')}
        value={code}
        onChange={(event) => setCode(event.currentTarget.value)}
        disabled={readOnly}
        data-autofocus
      />

      <Fieldset variant="unstyled" disabled={readOnly}>
        <LocalizedInput
          label={t('registries.name')}
          value={display}
          onChange={(next) => {
            setDisplay(next);
            // The refusal concerned the previous name — after the field is edited it is no longer true.
            if (upsert.error !== null) upsert.reset();
          }}
        />
      </Fieldset>
      {nameProblem !== null && (
        <Text size="sm" c="statusError" role="alert" mt="xs" data-registry-entry="name-required">
          {nameProblem.detail ?? nameProblem.title}
        </Text>
      )}

      {/* ⚠ Registry fields are described in its schema and each has its own type. For now
          the editor accepts them as text: the server knows the types and will reject a mismatching
          value with an explanation. A typed field per type is separate work,
          and doing it blind, without a single created registry, makes no sense. */}
      {registry.fields.length > 0 && (
        <Stack gap="xs" mt="sm">
          {/* A retired field is shown only where a value is stored, and only to read. */}
          {registry.fields.filter((field) => field.isRetired !== true || (initial.values[field.code] ?? '') !== '').map((field) => (
            <TextInput
              key={field.id}
              // ⛔ X-16: the label was the field code, the description — the raw type (`Decimal`).
              label={`${localized(field.nameL10n) || field.code}${field.isRetired === true ? ` (${t('registries.field.retired')})` : ''}`}
              // ⚠ `required`, not " *" in the label text: a screen reader announces an asterisk in a label
              // as "asterisk" and does not know the field is required.
              required={field.isRequired}
              description={`${field.code} · ${dataTypeLabel(field.dataType)}`}
              value={values[field.code] ?? ''}
              disabled={readOnly || field.isRetired === true}
              onChange={(event) => {
                // ⛔ The same defect class as `CreateDocumentModal.tsx`:
                // React nulls `event.currentTarget` right after the handler
                // finishes, and the `setValues` updater read it LAZILY — under
                // `StrictMode` (`main.tsx`) React deliberately calls the updater
                // TWICE, and the second call fails with `TypeError: Cannot read
                // properties of null (reading 'value')`, crashing the whole
                // app without an `ErrorBoundary` on the route.
                const value = event.currentTarget.value;

                setValues((current) => ({ ...current, [field.code]: value }));
              }}
            />
          ))}
        </Stack>
      )}

      {checked.question !== null && (
        <Suspense fallback={null}>
          <ValueReadersAlert question={checked.question} />
        </Suspense>
      )}

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={!canSave}
          loading={upsertLoading}
          onClick={checked.request}
        >
          {t('common.save')}
        </Button>
      </Group>
    </>
  );
}

/**
 * The validity window of an entry (`FR-8.5`).
 *
 * ⛔ This is a replacement for deletion, not an extra property. An entry that is no longer
 * used is closed with a date: its `Id` lies in cells, and deletion
 * would make historical documents unreadable.
 *
 * ⚠ The response carries the number of affected document rows — they are what becomes
 * **orphaned** (`FR-8.13`) and block submission. Showing this number before
 * how a person learns of the consequence from a submit refusal — and that is the point of the action.
 */
export function ValidityEditor({
  registryCode,
  entry,
  onClose,
}: {
  registryCode: string;
  entry: RegistryEntryDto | null;
  onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  // What the dialog was opened with; `version` is `undefined` until the record itself has been read.
  const [opening, setOpening] = useState<{ readonly id: number; readonly version?: string | null } | null>(null);

  // D01: the list the dialog was opened from may be old. The dates and the version of the save are those of the record as it is now.
  const detail = useQuery({
    queryKey: registryEntryKey(registryCode, entry?.id ?? 0),
    queryFn: () =>
      apiFetch<RegistryEntryDetailDto>(
        `/api/v1/registries/${encodeURIComponent(registryCode)}/entries/${String(entry?.id ?? 0)}`,
      ),
    enabled: entry !== null,
    gcTime: 0,
    staleTime: 0,
  });

  if (entry === null) {
    // The next opening reads the record again, also when it is the same one.
    if (opening !== null) setOpening(null);
  } else if (opening?.id !== entry.id) {
    setOpening({ id: entry.id });
  } else if (opening.version === undefined && detail.data !== undefined && !detail.isFetching) {
    // Once: a later read behind the open dialog must not pass the typed dates off as an answer to somebody else's.
    setOpening({ id: entry.id, version: detail.data.version ?? null });
    setFrom(detail.data.validFrom ?? '');
    setTo(detail.data.validTo ?? '');
  }

  // No date is typed before the record is read: it would be saved with the version of a change this person has not seen.
  const reading = entry !== null && opening?.version === undefined;

  const save = useMutation({
    mutationFn: () =>
      apiFetch<AffectedRowsResponse>(
        `/api/v1/registries/${encodeURIComponent(registryCode)}/entries/${entry?.id ?? 0}/validity`,
        {
          method: 'POST',
          body: JSON.stringify({
            // ⚠ An empty field is `null`, i.e. "no bound", not an empty
            // string: the server's `DateOnly?` tells them apart, and `''` would give 400.
            from: from.length === 0 ? null : from,
            to: to.length === 0 ? null : to,
            baseVersion: opening?.version ?? null,
          } satisfies SetValidityRequest),
        },
      ),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.entries(registryCode) });
      onClose();
      showDone(t('registries.validitySaved', { count: result.affectedRows }));
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const saveLoading = usePendingLoading(save.isPending);

  return (
    <Modal opened={entry !== null} onClose={onClose} title={t('registries.validity')}>
      {detail.error !== null && <ErrorAlert error={detail.error} onRetry={() => void detail.refetch()} />}

      <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" />}>
        {reading ? (
          <Skeleton height="var(--ecr-ctl-height)" />
        ) : (
          <DateOnlyInput
            label={t('registries.validFrom')}
            description={t('registries.validityHint')}
            value={from}
            onChange={setFrom}
            autoFocus
          />
        )}
      </Suspense>

      <Box mt="sm">
        <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" />}>
          {reading ? (
            <Skeleton height="var(--ecr-ctl-height)" />
          ) : (
            <DateOnlyInput label={t('registries.validTo')} value={to} onChange={setTo} />
          )}
        </Suspense>
      </Box>

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={reading}
          loading={saveLoading}
          onClick={() => {
            // ⛔ B145b: a closing dialog (`entry` already cleared, `Modal` still ~200 ms in the DOM) sends no request —
            // probe: a second click sent `POST …/entries/0/validity` (the address read `entry` at click time).
            if (entry === null || save.isPending) return;
            save.mutate();
          }}
        >
          {t('common.save')}
        </Button>
      </Group>
    </Modal>
  );
}
