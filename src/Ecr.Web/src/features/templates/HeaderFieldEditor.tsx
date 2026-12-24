import { useMemo, type JSX } from 'react';
import { Alert, Button, NumberInput, Select, Skeleton, Stack, Switch, TextInput } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { headerRoleOptions } from '@/features/registries/fieldRoles';
import { LookupTargetSelect } from '@/features/registries/LookupTargetSelect';
import { lookupTargetsQuery } from '@/features/registries/lookupTargets';
import { lookupTargetSelectData, useUnlistedTarget } from '@/features/registries/lookupTargetOptions';
import { t } from '@/shared/i18n';
import { DialogFooter } from '@/shared/ui/FormModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import { EditableDataTypes } from './column';
import {
  type HeaderFieldBlocker,
  type HeaderFieldDraft,
  whyCannotSaveHeaderField,
} from './headerField';

/**
 * The form of a document header field of a template version — modelled on `ColumnEditor.tsx`
 * (`W5.2`), the same registry choice for the `Lookup` type (`GET
 * /api/v1/registries`, a lazy request only when the form is open on a field
 * Lookup).
 *
 * ⚠ Without style, precision/scale, display format, default value
 * and unit of measure — a document header carries none of them
 * (`HeaderFieldDef.cs`): for columns they exist for the sake of the presentation layer
 * and the numeric types of a table, while a header field is one record per document, not
 * a cell.
 *
 * ⚠ The form decides nothing about the version state — just like `ColumnEditor`:
 * `disabled` only prevents filling in what will not be saved anyway
 * (`isEditable` is computed by the server, rejected by the domain, `ECR-TMPL-0409`).
 */
export function HeaderFieldEditor({
  draft,
  disabled,
  saving,
  onChange,
  onSubmit,
  onCancel,
}: {
  draft: HeaderFieldDraft;
  disabled: boolean;
  saving: boolean;
  onChange: (next: HeaderFieldDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
}): JSX.Element {
  const blocker = whyCannotSaveHeaderField(draft);
  const isLookup = draft.dataType === 'Lookup';

  // ✎ Permits: a Lookup target may also be a permit type header (`PRM_<TYPE>`) — the ordinary list hides them.
  const registries = useQuery({ ...lookupTargetsQuery(), enabled: isLookup });

  // The current target outside the list: name/description/inactivity - from GET /registries/by-id/{id} (a refusal - the label with the id).
  const unlistedTarget = useUnlistedTarget(draft.lookupRegistryDefId, registries.data);
  const registryOptions = useMemo(
    () => lookupTargetSelectData(registries.data ?? [], draft.lookupRegistryDefId, unlistedTarget),
    [registries.data, draft.lookupRegistryDefId, unlistedTarget],
  );

  return (
    <Stack gap="sm">
      <TextInput
        label={t('headerFields.code')}
        description={t('headerFields.codeHint')}
        value={draft.code}
        disabled={disabled || !draft.isNew}
        onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
      />

      <LocalizedInput
        label={t('headerFields.label')}
        description={t('headerFields.labelHint')}
        value={draft.labelL10n}
        onChange={(labelL10n) => onChange({ ...draft, labelL10n })}
      />

      <Select
        label={t('headerFields.dataType')}
        description={t('headerFields.dataTypeHint')}
        data={EditableDataTypes}
        value={draft.dataType}
        disabled={disabled || !draft.isNew}
        allowDeselect={false}
        onChange={(value) => {
          if (value === null) return;
          // A role that does not fit the new type is dropped at once: the form no longer offers it.
          const fits = headerRoleOptions(value, '').some((option) => option.value === draft.systemRole);
          onChange({ ...draft, dataType: value as HeaderFieldDraft['dataType'], systemRole: fits ? draft.systemRole : '' });
        }}
      />

      {headerRoleOptions(draft.dataType, draft.systemRole).length > 1 && (
        <Select
          allowDeselect={false}
          label={t('fieldRoles.label')}
          description={t('fieldRoles.hint')}
          disabled={disabled}
          value={draft.systemRole}
          data={headerRoleOptions(draft.dataType, draft.systemRole)}
          onChange={(value) => { if (value !== null) onChange({ ...draft, systemRole: value }); }}
        />
      )}

      <NumberInput
        label={t('headerFields.ordinal')}
        description={t('headerFields.ordinalHint')}
        disabled={disabled}
        value={draft.ordinal ?? ''}
        onChange={(value) =>
          onChange({ ...draft, ordinal: typeof value === 'number' ? value : null })
        }
      />

      <Switch
        label={t('headerFields.required')}
        disabled={disabled}
        checked={draft.isRequired}
        onChange={(event) => onChange({ ...draft, isRequired: event.currentTarget.checked })}
      />

      {/*
        ⛔ The D15 §0 directive, rule L10 (the same as in `ColumnEditor.tsx`):
        a refusal of `GET /api/v1/registries` must not look like "no registries
        were created" — an empty `Select` is not drawn here at all when there is
        no data.
      */}
      {isLookup && registries.error !== null && (
        <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />
      )}

      {isLookup && registries.error === null && registries.isPending && (
        <Skeleton height={60} radius="sm" data-registry-select="pending" />
      )}

      {/*
        ⚠ The registry choice field is shown ONLY for the Lookup type — the same
        mutation proof as in `headerFieldBody` (`headerField.ts`): if
        this condition is removed, the field would appear for other types, for which the server
        `SetLookup` would reject anyway.
      */}
      {isLookup && registries.error === null && !registries.isPending && (
        <LookupTargetSelect
          label={t('headerFields.lookupRegistryDefId')}
          description={t('headerFields.lookupRegistryDefIdHint')}
          disabled={disabled}
          nothingFoundMessage={t('headerFields.lookupRegistryDefIdEmpty')}
          data={registryOptions}
          value={draft.lookupRegistryDefId}
          onChange={(value) => onChange({ ...draft, lookupRegistryDefId: value })}
        />
      )}

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <DialogFooter>
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={disabled || blocker !== null} data-dialog-primary loading={saving} onClick={onSubmit}>
          {t('headerFields.save')}
        </Button>
      </DialogFooter>
    </Stack>
  );
}

/** The label of the reason why saving is not possible yet. */
function blockerLabel(blocker: HeaderFieldBlocker): string {
  switch (blocker) {
    case 'CodeEmpty':
      return t('headerFields.errCode');
    case 'CodeInvalid':
      return t('headerFields.errCodeInvalid');
    case 'Label':
      return t('headerFields.errLabel');
    case 'LookupRequired':
      return t('headerFields.errLookupRequired');
    default:
      return blocker;
  }
}
