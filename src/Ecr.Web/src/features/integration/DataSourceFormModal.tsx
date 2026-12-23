import { useState, type JSX } from 'react';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focusHooks';
import { Button, Checkbox, Group, Modal, NumberInput, Select, Stack, Switch, TextInput } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { language, t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { dataSourceName, freshVersionOf } from './DataSourcePage';
import {
  createDataSource,
  updateDataSource,
  type DataSource,
  type SaveDataSourceBody,
} from './dataSourceApi';
import { DataSourcesQueryKey } from './dataSourcesKey';
import { CredentialsStateKeys } from './credentialsStates';
import { FormTestConnection } from './FormTestConnection';
import {
  credentialsDraftOf,
  needsPasswordReentry,
  SourceCredentialsFields,
  supportsCredentials,
  type CredentialsDraft,
} from './SourceCredentialsFields';

/** Transports known to the server (`ExternalTransport`). */
const Transports: readonly SaveDataSourceBody['transport'][] = ['PiWebApi', 'PiSqlClient', 'Sql'];

type Transport = SaveDataSourceBody['transport'];

/** B-17: only the ENTERED value is monospaced; the hint under the field stays in the regular font (the root `ff` prop also hit it). */
const MonoInput = { input: { fontFamily: 'var(--mantine-font-family-monospace)' } } as const;

/**
 * Field hints by transport: what exactly to enter. Keys are literals (not concatenated) so that the catalog key
 * guard sees them. The content is checked against the server: `DataSourceHandlers.ValidateAsync`, `DataSourceEndpointPolicy`,
 * `SqlDataSource` (SqlClient string, `Catalog` overrides `Initial Catalog`), `PiWebApiDataSource`
 * (`assetdatabases/{Catalog}/elements`), `PiSqlClientDataSource` (ODBC string; `Catalog` is not read),
 * `EndpointFailover` (the fallback address — only PiWebApi and PiSqlClient).
 */
/** Literals in a conditional expression, not a concatenated key: the catalog key guard sees each one. */
function transportHint(transport: Transport): string {
  return t(
    transport === 'PiSqlClient'
      ? 'sources.transportHint.PiSqlClient'
      : transport === 'PiWebApi'
        ? 'sources.transportHint.PiWebApi'
        : 'sources.transportHint.Sql',
  );
}

function endpointHint(transport: Transport): string {
  return t(
    transport === 'PiSqlClient'
      ? 'sources.endpointHint.PiSqlClient'
      : transport === 'PiWebApi'
        ? 'sources.endpointHint.PiWebApi'
        : 'sources.endpointHint.Sql',
  );
}

function secondaryEndpointHint(transport: Transport): string {
  return t(
    transport === 'PiSqlClient'
      ? 'sources.secondaryEndpointHint.PiSqlClient'
      : transport === 'PiWebApi'
        ? 'sources.secondaryEndpointHint.PiWebApi'
        : 'sources.secondaryEndpointHint.Sql',
  );
}

function catalogHint(transport: Transport): string {
  return t(
    transport === 'PiSqlClient'
      ? 'sources.catalogHint.PiSqlClient'
      : transport === 'PiWebApi'
        ? 'sources.catalogHint.PiWebApi'
        : 'sources.catalogHint.Sql',
  );
}
/**
 * Placeholder examples are technical values, not a translation, so they are not in the catalog. Only neutral hosts
 * (`*.example.local`), without user names and passwords; for connection strings — only built-in
 * Windows authentication. `undefined` — there is no example (the field is not used for the transport).
 */
const EndpointExample: Readonly<Record<Transport, string>> = {
  PiSqlClient: 'Driver={PI SQL Client};AF Server=pi.example.local;AF Database=ECR;Integrated Security=SSPI',
  PiWebApi: 'https://pi.example.local/piwebapi',
  Sql: 'Server=sql01.example.local;Database=Reports;Integrated Security=true',
};

const SecondaryExample: Readonly<Record<Transport, string | undefined>> = {
  PiSqlClient: 'Driver={PI SQL Client};AF Server=pi02.example.local;AF Database=ECR;Integrated Security=SSPI',
  PiWebApi: 'https://pi02.example.local/piwebapi',
  Sql: undefined,
};

const CatalogExample: Readonly<Record<Transport, string | undefined>> = {
  PiSqlClient: undefined,
  PiWebApi: 'ECR',
  Sql: 'Reports',
};

/**
 * Whether the transport reads the field. ⛔ Sql has no fallback address (`EndpointFailover` — only PiWebApi and PiSqlClient),
 * PiSqlClient does not read the catalog (the database is `AF Database` in the connection string); the server rejects a value
 * of such a field with `dataSourceFieldNotRead`. So an empty field for such a transport is hidden, while an already entered or
 * stored value is shown read-only with an explanation and a "Clear" button — it does not vanish silently.
 */
const ReadsSecondary: Readonly<Record<Transport, boolean>> = { PiSqlClient: true, PiWebApi: true, Sql: false };
const ReadsCatalog: Readonly<Record<Transport, boolean>> = { PiSqlClient: false, PiWebApi: true, Sql: true };

/**
 * Button to clear a field the transport does not read. ⚠ There is at most one such field in the form (Sql reads the catalog,
 * PiSqlClient — the fallback address), so the button name is unambiguous even without the field name.
 */
function ClearUnused({ onClear }: { readonly onClear: () => void }): JSX.Element {
  return (
    <Button variant="subtle" size="xs" mr="xs" onClick={onClear} data-clear-unused="">
      {t('sources.clearUnusedField')}
    </Button>
  );
}

type FailedField =
  | 'code'
  | 'endpoint'
  | 'secondaryEndpoint'
  | 'catalog'
  | 'secretConfirmation'
  | 'userName'
  | 'password'
  | 'confirmEndpointChange';

/**
 * Server refusals that belong to a SPECIFIC field — by `messageKey`.
 *
 * ⛔ `dataSourceSecretReentryRequired` (S3): the address is new, and the environment secret
 * is not confirmed for this source — the refusal stands next to the secret field.
 *
 * The remaining refusals (`dataSourceInvalid`, 403, 5xx) — a general `ErrorAlert` above
 * the buttons.
 *
 * ⚠ The server throws `dataSourceEndpointCarriesSecret` for either of the two addresses and
 * names it with the top-level field `field` (`endpoint` | `secondaryEndpoint`).
 * Without `field` (an old server) — next to the PRIMARY one: the client does not invent its own rule of "where exactly
 * the credentials are".
 */
const FieldOfKey: Readonly<Record<string, FailedField>> = {
  'err.ECR-REQ-0422.dataSourceEndpointCarriesSecret': 'endpoint',
  // D1: the address policy (SSRF) — the refusal stands next to the address field, not as a general alert.
  'err.ECR-REQ-0422.dataSourceEndpointScheme': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointHostForbidden': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointMalformed': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointHostNotAllowed': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointSqlScheme': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointSqlLinkLocal': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointSqlForbiddenOption': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointNotConnectionString': 'endpoint',
  // SRC-1 (#1137): PI SQL Client without `Driver={PI SQL Client}` — the refusal text itself names the driver.
  'err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed': 'endpoint',
  // A field the transport does not read: the server names it in `field` (`secondaryEndpoint` | `catalog`).
  'err.ECR-REQ-0422.dataSourceFieldNotRead': 'secondaryEndpoint',
  'err.ECR-REQ-0422.dataSourceCodeTaken': 'code',
  'err.ECR-REQ-0422.dataSourceSecretReentryRequired': 'secretConfirmation',
  // P-1126-SRCCRED: the address, transport or login changed — the password is entered again, next to the password field.
  'err.ECR-REQ-0422.dataSourcePasswordReentryRequired': 'password',
  'err.ECR-REQ-0422.dataSourceCredentialsInvalid': 'userName',
  // Characters that break an ODBC string (`{`, `}`, `;`): next to the field where they were entered (the field is given in `field`, by default — the password).
  'err.ECR-REQ-0422.dataSourceCredentialsCharacters': 'password',
  // Sql with a password: Encrypt=false / TrustServerCertificate=true in the address — next to the address field.
  'err.ECR-REQ-0422.dataSourcePasswordUnencrypted': 'endpoint',
  'err.ECR-REQ-0422.dataSourceEndpointChangeUnconfirmed': 'confirmEndpointChange',
};

interface FieldFailure {
  readonly field: FailedField;
  readonly text: string;
}

/** Refusal → the field next to which to show it; `null` — the refusal is not about a field. */
export function fieldFailureOf(error: unknown): FieldFailure | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 422) return null;

  const key = error.problem.extensions2?.['messageKey'];
  if (typeof key !== 'string') return null;

  const byKey = FieldOfKey[key];
  if (byKey === undefined) return null;

  const named = error.problem.extensions2?.['field'];
  const field =
    (byKey === 'endpoint' && named === 'secondaryEndpoint') ||
    (key === 'err.ECR-REQ-0422.dataSourceFieldNotRead' && named === 'catalog')
      ? named
      : byKey;

  // Characters in the login: the server may name the field `userName`.
  const finalField = key === 'err.ECR-REQ-0422.dataSourceCredentialsCharacters' && named === 'userName' ? 'userName' : field;

  const code = error.problem.extensions2?.['code'];

  return { field: finalField, text: t(key, typeof code === 'string' ? { code } : undefined) };
}

/** PI SQL Client breaks the ODBC string on `{`, `}`, `;` in the login and password (server: `dataSourceCredentialsCharacters`). */
const OdbcBreakers = /[{};]/;

function credentialCharactersProblem(draft: Pick<Draft, 'userName' | 'password'>): 'userName' | 'password' | null {
  if (OdbcBreakers.test(draft.userName)) return 'userName';
  if (OdbcBreakers.test(draft.password)) return 'password';

  return null;
}

/** A save refusal "password is not read / rejected" → state key; `null` — the refusal is not about this. */
function credentialsStateOf(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const key = error.problem.extensions2?.['messageKey'];

  return typeof key === 'string' && key in CredentialsStateKeys ? key : null;
}

/** Form draft: strings — as the person sees them, `null` only in the number. */
interface Draft extends CredentialsDraft {
  code: string;
  name: string;
  transport: SaveDataSourceBody['transport'];
  endpoint: string;
  secondaryEndpoint: string;
  catalog: string;
  maxParallel: number | null;
  isActive: boolean;
  /** A re-entered secret; lives only in the draft, never in the list. */
  secretConfirmation: string;
  /** Explicit confirmation of changing the address of a source with Windows authentication (no secret). */
  confirmEndpointChange: boolean;
}

/** Whether the edit changes the transport or the address (literal comparison; the final word is the server's). */
function addressChanged(draft: Draft, source: DataSource | null): boolean {
  return (
    source !== null &&
    (draft.transport !== source.transport ||
      draft.endpoint.trim() !== source.endpoint.trim() ||
      draft.secondaryEndpoint.trim() !== (source.secondaryEndpoint ?? '').trim())
  );
}

/** Editing the address of a source WITHOUT a secret (Windows authentication) requires explicit confirmation. */
export function needsEndpointConfirmation(draft: Draft, source: DataSource | null): boolean {
  // ⚠ P-1126-SRCCRED: confirmation is needed when AFTER saving the mode is Windows (including UserPassword→Windows
  // with a new address). If the mode stays UserPassword, re-entering the password covers the target change.
  const resultingWindows = !supportsCredentials(draft.transport) || draft.authMode === 'Windows';

  return source !== null && resultingWindows && !source.hasSecret && addressChanged(draft, source);
}

/**
 * Whether the edit leads the source secret to a NEW address (S3).
 *
 * ⚠ The comparison is literal — wider than the server's (the server does not count a change in the host's
 * case or a trailing `/`). An extra field costs one input; a missed one — `422`
 * after pressing "Save". The final word is the server's: its refusal
 * `dataSourceSecretReentryRequired` opens the field too.
 */
export function needsSecretReentry(draft: Draft, source: DataSource | null): boolean {
  if (source === null || !source.hasSecret) return false;

  return (
    draft.transport !== source.transport ||
    draft.endpoint.trim() !== source.endpoint.trim() ||
    draft.secondaryEndpoint.trim() !== (source.secondaryEndpoint ?? '').trim()
  );
}

function draftOf(source: DataSource | null): Draft {
  return {
    code: source?.code ?? '',
    name: source === null ? '' : (source.nameL10n[language()] ?? dataSourceName(source)),
    // D-212: the default transport of a new connection — PI SQL (views are the main channel), not PI Web API.
    transport: source?.transport ?? 'PiSqlClient',
    endpoint: source?.endpoint ?? '',
    secondaryEndpoint: source?.secondaryEndpoint ?? '',
    catalog: source?.catalog ?? '',
    maxParallel: source?.maxParallel ?? null,
    isActive: source?.isActive ?? true,
    secretConfirmation: '',
    confirmEndpointChange: false,
    ...credentialsDraftOf(source),
  };
}

/**
 * Request body from the draft.
 *
 * ⚠ The name is written in the interface language ON TOP of the existing languages, not instead of them:
 * an edit in English must not erase the Russian and Kazakh names.
 *
 * ⚠ The server ignores `isActive` on creation — so there is no switch in the
 * create form, and the body has `true`.
 */
export function bodyOf(draft: Draft, base: DataSource | null): SaveDataSourceBody {
  const optional = (value: string): string | null => (value.trim().length === 0 ? null : value);

  // ⚠ PiWebApi has no login sign-in: a source with a login that moved to PiWebApi becomes Windows (and the password is erased).
  const credentials = supportsCredentials(draft.transport);
  const userPassword = credentials && draft.authMode === 'UserPassword';

  return {
    code: base?.code ?? draft.code,
    nameL10n: { ...(base?.nameL10n ?? {}), [language()]: draft.name },
    transport: draft.transport,
    endpoint: draft.endpoint,
    secondaryEndpoint: optional(draft.secondaryEndpoint),
    catalog: optional(draft.catalog),
    maxParallel: draft.maxParallel,
    isActive: base === null ? true : draft.isActive,
    // ⛔ Only when the person entered it: the server checks and does not store.
    secretConfirmation: draft.secretConfirmation.length === 0 ? null : draft.secretConfirmation,
    // `true` only when the person confirmed and it is an edit (not needed on creation).
    confirmEndpointChange: base !== null && draft.confirmEndpointChange,
    authMode: credentials ? draft.authMode : base?.authMode === 'UserPassword' ? 'Windows' : null,
    userName: userPassword ? draft.userName.trim() : null,
    // ⛔ Only what was entered THIS time; we do not trim spaces at the edges — the password may have them.
    password: userPassword && draft.password.length > 0 ? draft.password : null,
    clearPassword: draft.clearPassword || (!credentials && base?.authMode === 'UserPassword'),
  };
}

/**
 * Create (`source === null`) or edit a connection (`FR-14.3`, `UI-09`).
 *
 * ⛔ There is NO "set secret" field (`Q15-06`): sources go under a service
 * account. The server rejects credentials in the address with `422
 * dataSourceEndpointCarriesSecret` — the refusal stands next to the address field.
 *
 * ⛔ S3: if the environment provides a secret for this source (`hasSecret`) and the edit
 * changes the transport or address, a "secret again" field appears — without it
 * the server will not let the secret go to a new address. This is a confirmation, not a save.
 *
 * ⛔ An edit sends `If-Match` with the `rowVersion` of the row that was SHOWN to the person.
 * Someone changed the connection between the read and the save — `409 dataSourceChanged`:
 * the reason is above the buttons, "Save" is blocked, and the "take the fresh version" button
 * takes the current version from the refusal body and re-reads the list. The person's fields
 * stay meanwhile — they see what changed and save again deliberately.
 *
 * ⛔ The draft lives while the dialog is open: any refusal leaves what was entered
 * as is, and a list re-read during editing does not overwrite the draft
 * (`useState` reads `source` only on mount).
 */
export function DataSourceFormModal({
  opened,
  source,
  onClose,
}: {
  readonly opened: boolean;
  readonly source: DataSource | null;
  readonly onClose: () => void;
}): JSX.Element {
  useReturnFocusOnUnmount();
  return (
    <Modal
      opened={opened}
      onClose={onClose}
      title={
        source === null
          ? t('sources.newConnection')
          : t('sources.editTitle', { name: dataSourceName(source) })
      }
    >
      {/* The form is mounted on every opening: the draft of the previous attempt
          does not carry over to the next. */}
      {opened && <DataSourceForm source={source} onDone={onClose} />}
    </Modal>
  );
}

function DataSourceForm({
  source,
  onDone,
}: {
  readonly source: DataSource | null;
  readonly onDone: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<Draft>(() => draftOf(source));

  // ⚠ The version sent in `If-Match`: first — of the shown row; after `409` —
  // the one the server named current, and only when the person took it themselves.
  const [rowVersion, setRowVersion] = useState<string>(() => source?.rowVersion ?? '');

  // ⚠ The server asked for a secret (including on CREATE, when a secret for this code
  // is already set in the environment — the client cannot know this): the field stays
  // open until the end of the dialog, rather than vanishing for the next request.
  const [secretAsked, setSecretAsked] = useState(false);

  // ⚠ The same for confirming an address change (a Negotiate source): the server knows
  // about the "Negotiate" secret, the client only `hasSecret`.
  const [endpointAsked, setEndpointAsked] = useState(false);

  // ⚠ The server asked for the password again (422 reentry, "not read"/"rejected"): the field stays open.
  const [passwordAsked, setPasswordAsked] = useState(false);

  const save = useMutation({
    mutationFn: (body: SaveDataSourceBody) =>
      source === null ? createDataSource(body) : updateDataSource(source.id, body, rowVersion),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: DataSourcesQueryKey });
      notifications.show({ message: t(source === null ? 'sources.created' : 'sources.saved') });
      onDone();
    },
    onError: (error) => {
      const failed = fieldFailureOf(error)?.field;
      if (failed === 'secretConfirmation') setSecretAsked(true);
      if (failed === 'confirmEndpointChange') setEndpointAsked(true);
      if (failed === 'password' || credentialsStateOf(error) !== null) setPasswordAsked(true);
    },
  });

  const set = <K extends keyof Draft>(key: K, value: Draft[K]): void => {
    setDraft((current) => ({ ...current, [key]: value }));
  };

  const patch = (changes: Partial<CredentialsDraft>): void => {
    setDraft((current) => ({ ...current, ...changes }));
  };

  const onField = fieldFailureOf(save.error);
  const general = save.error !== null && onField === null ? save.error : null;
  const fresh = freshVersionOf(save.error);

  const takeFresh = (version: string): void => {
    setRowVersion(version);
    save.reset();
    void queryClient.invalidateQueries({ queryKey: DataSourcesQueryKey });
  };

  // ⚠ Only required-ness — what the server demands equally and without which the request
  // would certainly give `422`. There are no format rules of our own here.
  const secretNeeded = needsSecretReentry(draft, source);
  const secretShown = secretNeeded || secretAsked;

  const confirmNeeded = needsEndpointConfirmation(draft, source);
  const confirmShown = confirmNeeded || endpointAsked;

  const userPassword = supportsCredentials(draft.transport) && draft.authMode === 'UserPassword';
  const storedPassword = source !== null && source.authMode === 'UserPassword' && source.hasPassword;
  const stateKey =
    credentialsStateOf(save.error) ??
    (source?.credentialsState === 'Rejected'
      ? 'err.ECR-INT-0502.credentialsRejected'
      : source?.credentialsState === 'Unreadable'
        ? 'err.ECR-INT-0502.credentialsUnreadable'
        : null);
  const passwordNeeded =
    userPassword &&
    (!storedPassword || needsPasswordReentry(draft, source) || passwordAsked || stateKey !== null || draft.changingPassword);

  const badChars = userPassword && draft.transport === 'PiSqlClient' ? credentialCharactersProblem(draft) : null;

  const incomplete =
    badChars !== null ||
    (userPassword && (draft.userName.trim().length === 0 || (passwordNeeded && draft.password.length === 0))) ||
    draft.name.trim().length === 0 ||
    draft.endpoint.trim().length === 0 ||
    (source === null && draft.code.trim().length === 0) ||
    (secretNeeded && draft.secretConfirmation.length === 0) ||
    (confirmShown && !draft.confirmEndpointChange);

  return (
    <Stack gap="sm" data-data-source-form="">
      <TextInput
        label={t('sources.code')}
        value={draft.code}
        onChange={(event) => set('code', event.currentTarget.value)}
        // ⚠ The code does not change: collection entities rely on it.
        disabled={source !== null}
        description={source === null ? t('sources.codeHint') : t('sources.codeFixed')}
        placeholder={source === null ? 'PI_MAIN' : undefined}
        error={onField?.field === 'code' ? onField.text : undefined}
        required={source === null}
        styles={MonoInput}
        autoComplete="off"
        spellCheck={false}
      />

      <TextInput
        label={t('sources.name')}
        description={t('sources.nameHint')}
        placeholder={t('sources.namePlaceholder')}
        value={draft.name}
        onChange={(event) => set('name', event.currentTarget.value)}
        required
      />

      <Select
        label={t('sources.transport')}
        description={transportHint(draft.transport)}
        data={Transports.map((value) => ({ value, label: value }))}
        value={draft.transport}
        onChange={(value) => {
          if (value !== null) set('transport', value as SaveDataSourceBody['transport']);
        }}
        allowDeselect={false}
      />

      <TextInput
        label={t('sources.endpoint')}
        description={endpointHint(draft.transport)}
        placeholder={EndpointExample[draft.transport]}
        value={draft.endpoint}
        onChange={(event) => set('endpoint', event.currentTarget.value)}
        error={onField?.field === 'endpoint' ? onField.text : undefined}
        required
        styles={MonoInput}
        autoComplete="off"
        spellCheck={false}
        data-field="endpoint"
      />

      {(ReadsSecondary[draft.transport] || draft.secondaryEndpoint.length > 0) && (
        <TextInput
          label={t('sources.secondaryEndpoint')}
          description={secondaryEndpointHint(draft.transport)}
          placeholder={SecondaryExample[draft.transport]}
          value={draft.secondaryEndpoint}
          onChange={(event) => set('secondaryEndpoint', event.currentTarget.value)}
          // The transport does not read the field, but a value exists: read-only and clearable (the server will not store it).
          readOnly={!ReadsSecondary[draft.transport]}
          rightSectionWidth={ReadsSecondary[draft.transport] ? undefined : 'auto'}
          rightSection={
            ReadsSecondary[draft.transport] ? undefined : (
              <ClearUnused onClear={() => set('secondaryEndpoint', '')} />
            )
          }
          error={onField?.field === 'secondaryEndpoint' ? onField.text : undefined}
          styles={MonoInput}
          autoComplete="off"
          spellCheck={false}
          data-field="secondaryEndpoint"
        />
      )}

      {/* ⛔ S3: the environment secret goes only to an address confirmed by someone
          who knows it. The value is stored neither here nor on the server. */}
      {/* ⚠ `TextInput type="password"`, not `PasswordInput`: the latter does not link
          the error text to the field (`aria-describedby`), and the screen reader would not hear
          why saving was refused. */}
      {secretShown && (
        <TextInput
          type="password"
          label={t('sources.secretConfirmation')}
          description={t('sources.secretConfirmationHint')}
          value={draft.secretConfirmation}
          onChange={(event) => set('secretConfirmation', event.currentTarget.value)}
          error={onField?.field === 'secretConfirmation' ? onField.text : undefined}
          required={secretNeeded}
          autoComplete="new-password"
          data-field="secretConfirmation"
        />
      )}

      {/* ⛔ The address of a source with Windows authentication changes only deliberately:
          the service account will go to the new host. */}
      {confirmShown && (
        <Checkbox
          label={t('sources.confirmEndpointChange')}
          checked={draft.confirmEndpointChange}
          onChange={(event) => set('confirmEndpointChange', event.currentTarget.checked)}
          error={onField?.field === 'confirmEndpointChange' ? onField.text : undefined}
          data-field="confirmEndpointChange"
        />
      )}

      {(ReadsCatalog[draft.transport] || draft.catalog.length > 0) && (
        <TextInput
          label={t('sources.catalog')}
          description={catalogHint(draft.transport)}
          placeholder={CatalogExample[draft.transport]}
          value={draft.catalog}
          onChange={(event) => set('catalog', event.currentTarget.value)}
          readOnly={!ReadsCatalog[draft.transport]}
          rightSectionWidth={ReadsCatalog[draft.transport] ? undefined : 'auto'}
          rightSection={
            ReadsCatalog[draft.transport] ? undefined : (
              <ClearUnused onClear={() => set('catalog', '')} />
            )
          }
          error={onField?.field === 'catalog' ? onField.text : undefined}
          styles={MonoInput}
          autoComplete="off"
          spellCheck={false}
          data-field="catalog"
        />
      )}

      {supportsCredentials(draft.transport) && (
        <SourceCredentialsFields
          source={source}
          draft={draft}
          passwordRequired={passwordNeeded}
          passwordError={
            badChars === 'password'
              ? t('err.ECR-REQ-0422.dataSourceCredentialsCharacters')
              : onField?.field === 'password'
                ? onField.text
                : undefined
          }
          userNameError={
            badChars === 'userName'
              ? t('err.ECR-REQ-0422.dataSourceCredentialsCharacters')
              : onField?.field === 'userName'
                ? onField.text
                : undefined
          }
          stateKey={stateKey}
          onChange={patch}
        />
      )}

      {supportsCredentials(draft.transport) && (
        <FormTestConnection
          // The code of the stored connection — the same key as in the card (one source check at a time); in a new one — the typed one.
          code={source?.code ?? (draft.code.trim().length > 0 ? draft.code.trim() : 'new')}
          disabled={badChars !== null || draft.endpoint.trim().length === 0 || (userPassword && draft.userName.trim().length === 0)}
          sourceName={draft.name.trim().length > 0 ? draft.name.trim() : draft.code}
          onEnterPassword={() => patch({ changingPassword: true })}
          build={() => {
            const body = bodyOf(draft, source);
            return {
              sourceId: source?.id ?? null,
              transport: body.transport,
              endpoint: draft.endpoint,
              secondaryEndpoint: body.secondaryEndpoint ?? null,
              catalog: body.catalog ?? null,
              authMode: body.authMode ?? 'Windows',
              userName: body.userName ?? null,
              password: body.password ?? null,
            };
          }}
        />
      )}

      <NumberInput
        label={t('sources.maxParallel')}
        description={t('sources.maxParallelHint')}
        placeholder="4"
        value={draft.maxParallel ?? ''}
        onChange={(value) => set('maxParallel', typeof value === 'number' ? value : null)}
        min={1}
        max={32}
        allowDecimal={false}
        allowNegative={false}
      />

      {source !== null && (
        <Switch
          label={t('sources.isActive')}
          checked={draft.isActive}
          onChange={(event) => set('isActive', event.currentTarget.checked)}
        />
      )}

      {general !== null && <ErrorAlert error={general} />}

      {fresh !== null && (
        <Group gap="xs">
          <Button variant="default" onClick={() => takeFresh(fresh)} data-take-fresh="">
            {t('sources.reloadCurrent')}
          </Button>
        </Group>
      )}

      <Group justify="flex-end" gap="xs">
        <Button variant="default" onClick={onDone}>
          {t('common.cancel')}
        </Button>

        <Button
          loading={save.isPending}
          // ⛔ We do not save on top of an unresolved conflict: the same version
          // would give the same `409`.
          disabled={incomplete || fresh !== null}
          onClick={() => save.mutate(bodyOf(draft, source))}
        >
          {source === null ? t('sources.create') : t('common.save')}
        </Button>
      </Group>
    </Stack>
  );
}
