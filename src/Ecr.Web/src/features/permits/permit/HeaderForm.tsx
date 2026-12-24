import { useEffect, useRef, useState, type JSX } from 'react';
import { Button, Checkbox, Group, Input, Stack, TextInput, Title } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatDate } from '@/shared/format/datetime';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { KeyValue } from '@/shared/ui/KeyValue';
import { showApiError, showDone } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { updatePermit } from '../api/permitsApi';
import type { Permit, PermitReportingFlags, UpdatePermitRequest } from '../api/types';
import { isFieldSetChanged } from '../lib/lifecycleText';
import { DateField } from './DateField';
import { FurtherFields } from './FurtherFields';
import { furtherBody, furtherErrors, missingFields, valuesOf, type FurtherField, type FurtherValues } from './furtherModel';
import { localName, PermitLocationMax, PermitNumberMax } from './names';
import { permitKeys } from './permitQueries';
import './permit.css';

/** Rejection code "token stale / permit expired" (`PUT /permits/{id}`): the screen re-reads the permit. */
export const PermitStateConflictCode = 'ECR-PRM-4096';

interface HeaderDraft {
  readonly number: string;
  readonly location: string;
  readonly issueDate: string;
  readonly validFrom: string;
  readonly validTo: string;
  readonly actualEnd: string;
  readonly flags: PermitReportingFlags;
  readonly further: FurtherValues;
}

function draftOf(permit: Permit): HeaderDraft {
  return {
    number: permit.number,
    location: permit.location ?? '',
    issueDate: permit.issueDate ?? '',
    validFrom: permit.validFrom ?? '',
    validTo: permit.validTo ?? '',
    actualEnd: permit.actualEnd ?? '',
    flags: permit.reportingFlags,
    further: valuesOf(permit.fields),
  };
}

/** Header errors before sending: a mirror of server checks (number, validity half-interval). */
export function headerErrors(draft: HeaderDraft): { number?: string; validFrom?: string; validTo?: string } {
  const errors: { number?: string; validFrom?: string; validTo?: string } = {};
  if (draft.number.trim() === '') errors.number = t('permits.page.header.numberRequired');
  if (draft.validFrom === '') errors.validFrom = t('permits.page.header.dateRequired');
  if (draft.validTo === '') errors.validTo = t('permits.page.header.dateRequired');
  else if (draft.validFrom !== '' && draft.validTo <= draft.validFrom) {
    errors.validTo = t('permits.page.header.validToAfter');
  }
  return errors;
}

function sameDraft(a: HeaderDraft, b: HeaderDraft): boolean {
  return (
    a.number === b.number &&
    a.location === b.location &&
    a.issueDate === b.issueDate &&
    a.validFrom === b.validFrom &&
    a.validTo === b.validTo &&
    a.actualEnd === b.actualEnd &&
    a.flags.form300 === b.flags.form300 &&
    a.flags.form301 === b.flags.form301 &&
    a.flags.form302 === b.flags.form302 &&
    a.flags.tox === b.flags.tox &&
    Object.keys(a.further).every((code) => a.further[code] === b.further[code])
  );
}

function formsLabel(flags: PermitReportingFlags): string {
  const names = [
    flags.form300 ? t('permits.page.header.form300') : null,
    flags.form301 ? t('permits.page.header.form301') : null,
    flags.form302 ? t('permits.page.header.form302') : null,
    flags.tox ? t('permits.page.header.tox') : null,
  ].filter((name): name is string => name !== null);
  return names.length === 0 ? t('permits.page.header.noForms') : names.join(', ');
}

function day(value: string | null): string {
  return value === null || value === '' ? '' : formatDate(value);
}

function furtherText(field: FurtherField): string {
  const value = field.value ?? '';
  switch (field.dataType) {
    case 'Bool':
      if (value === '') return '';
      return value === 'true' ? t('permits.table.yes') : t('permits.table.no');
    case 'Date':
      return day(value);
    case 'Int':
    case 'Decimal':
      return formatDecimal(value) ?? value;
    default:
      return value;
  }
}

/** Read-only header (finished permit or no right): a list of pairs, as in the mockup. */
function ReadOnlyHeader({ permit }: { readonly permit: Permit }): JSX.Element {
  return (
    <Stack gap="md">
      <KeyValue
        items={[
          { label: t('permits.page.header.number'), value: permit.number, mono: true },
          // U-4 (audit 2026-11): the type name in the interface language, the code as a fallback (like the page subtitle).
          { label: t('permits.page.header.type'), value: localName(permit.typeNameL10n) || permit.typeCode },
          { label: t('permits.page.header.location'), value: permit.location ?? '' },
          { label: t('permits.page.header.issueDate'), value: day(permit.issueDate) },
          { label: t('permits.page.header.valid'), value: `${day(permit.validFrom)} – ${day(permit.validTo)}` },
          { label: t('permits.page.header.actualEnd'), value: day(permit.actualEnd) },
          { label: t('permits.page.header.reportedIn'), value: formsLabel(permit.reportingFlags) },
        ]}
      />
      {permit.fields.length > 0 && (
        <div data-testid="permit-further">
          <Title order={3} size="h5" mb="xs">
            {t('permits.further.title')}
          </Title>
          <KeyValue items={permit.fields.map((field) => ({ label: localName(field.nameL10n) || field.code, value: furtherText(field) }))} />
        </div>
      )}
    </Stack>
  );
}

function EditableHeader({ permit }: { readonly permit: Permit }): JSX.Element {
  const queryClient = useQueryClient();
  const original = draftOf(permit);
  const [draft, setDraft] = useState<HeaderDraft>(original);
  const [shownErrors, setShownErrors] = useState(false);

  const save = useMutation<Permit, Error, UpdatePermitRequest>({
    mutationKey: ['permits', 'item', permit.id, 'update'],
    mutationFn: (body) => updatePermit(permit.id, body),
    onSuccess: (next) => {
      queryClient.setQueryData(permitKeys.item(permit.id), next);
      void queryClient.invalidateQueries({ queryKey: ['permits', 'list'] });
      showDone(t('permits.page.header.saved'));
    },
    onError: (error) => {
      showApiError(error);
      // Token stale: someone else's edit or the permit expired. The screen takes the fresh permit, the form is rebuilt from it.
      // The type has other fields now: the permit is the same, so what was entered stays and the new field appears, marked.
      if ((error instanceof EcrApiError && error.problem.errorCode === PermitStateConflictCode) || isFieldSetChanged(error)) {
        void queryClient.invalidateQueries({ queryKey: permitKeys.item(permit.id) });
      }
    },
  });
  const saving = usePendingLoading(save.isPending);

  const errors = shownErrors ? headerErrors(draft) : {};
  const further = shownErrors ? furtherErrors(permit.fields, draft.further) : {};
  const wrong = Object.keys(errors).length + Object.keys(further).length;
  const dirty = !sameDraft(draft, original);
  // The flag looks filled in ("No") but was never saved: Save must be possible without touching it.
  const unsavedFlag = missingFields(permit.fields).some((field) => field.dataType === 'Bool');
  const dirtyRef = useRef(dirty);
  dirtyRef.current = dirty;

  // U-1 (audit 2026-11): an unsaved header is not lost silently when leaving the page or closing the tab (UnsavedGuard).
  useEffect(
    () => registerUnsavedSource(`permit-header-${String(permit.id)}`, { hasUnsaved: () => dirtyRef.current }),
    [permit.id],
  );

  function set<K extends keyof HeaderDraft>(key: K, value: HeaderDraft[K]): void {
    setDraft((current) => ({ ...current, [key]: value }));
  }

  function submit(): void {
    if (save.isPending) return;
    setShownErrors(true);
    if (Object.keys(headerErrors(draft)).length + Object.keys(furtherErrors(permit.fields, draft.further)).length > 0) return;
    save.mutate({
      number: draft.number.trim(),
      location: draft.location.trim() === '' ? null : draft.location.trim(),
      issueDate: draft.issueDate === '' ? null : draft.issueDate,
      validFrom: draft.validFrom,
      validTo: draft.validTo,
      actualEnd: draft.actualEnd === '' ? null : draft.actualEnd,
      reportingFlags: draft.flags,
      rowVersion: permit.rowVersion,
      ...(permit.fields.length > 0 ? { fields: furtherBody(permit.fields, draft.further) } : {}),
    });
  }

  const flag = (key: keyof PermitReportingFlags, label: string): JSX.Element => (
    <Checkbox
      label={label}
      checked={draft.flags[key]}
      onChange={(event) => set('flags', { ...draft.flags, [key]: event.currentTarget.checked })}
    />
  );

  return (
    <form
      onSubmit={(event) => {
        event.preventDefault();
        submit();
      }}
      noValidate
      aria-label={t('permits.page.header.title')}
    >
      <Stack gap="md">
        <fieldset className="pp-group">
          <legend>{t('permits.page.header.groupIdentity')}</legend>
          <div className="pp-fields">
            <TextInput
              label={t('permits.page.header.number')}
              required
              maxLength={PermitNumberMax}
              value={draft.number}
              error={errors.number}
              onChange={(event) => set('number', event.currentTarget.value)}
            />
            <TextInput
              label={t('permits.page.header.location')}
              maxLength={PermitLocationMax}
              value={draft.location}
              onChange={(event) => set('location', event.currentTarget.value)}
            />
          </div>
        </fieldset>
        <fieldset className="pp-group">
          <legend>{t('permits.page.header.groupValidity')}</legend>
          <div className="pp-fields">
            <DateField
              label={t('permits.page.header.issueDate')}
              value={draft.issueDate}
              onChange={(value) => set('issueDate', value)}
            />
            <DateField
              label={t('permits.page.header.validFrom')}
              required
              value={draft.validFrom}
              error={errors.validFrom}
              onChange={(value) => set('validFrom', value)}
            />
            <DateField
              label={t('permits.page.header.validTo')}
              description={t('permits.page.header.validToHint')}
              required
              value={draft.validTo}
              error={errors.validTo}
              onChange={(value) => set('validTo', value)}
            />
            <DateField
              label={t('permits.page.header.actualEnd')}
              value={draft.actualEnd}
              onChange={(value) => set('actualEnd', value)}
            />
          </div>
        </fieldset>
        <fieldset className="pp-group">
          <legend>{t('permits.page.header.groupForms')}</legend>
          <Group gap="lg">
            {flag('form300', t('permits.page.header.form300'))}
            {flag('form301', t('permits.page.header.form301'))}
            {flag('form302', t('permits.page.header.form302'))}
            {flag('tox', t('permits.page.header.tox'))}
          </Group>
        </fieldset>
        {permit.fields.length > 0 && (
          <fieldset className="pp-group">
            <legend>{t('permits.further.title')}</legend>
            <FurtherFields
              fields={permit.fields}
              values={draft.further}
              errors={further}
              onChange={(code, value) => setDraft((current) => ({ ...current, further: { ...current.further, [code]: value } }))}
            />
          </fieldset>
        )}
        {wrong > 0 && (
          <Input.Error role="alert" size="sm">
            {t('permits.further.nothingSaved', { count: wrong })}
          </Input.Error>
        )}
        <Group justify="flex-end" gap="xs">
          <Button
            variant="default"
            disabled={!dirty || save.isPending}
            onClick={() => {
              setDraft(original);
              setShownErrors(false);
            }}
          >
            {t('permits.page.header.discard')}
          </Button>
          <Button type="submit" loading={saving} disabled={!dirty && !unsavedFlag}>
            {t('permits.page.header.save')}
          </Button>
        </Group>
      </Stack>
    </form>
  );
}

/**
 * Permit header: a form by groups (Identity · Validity · Reporting forms, and Further details if the type has such fields) for a draft and a valid permit with write
 * right, otherwise a list of pairs. `key` on the token: a saved or re-read permit rebuilds the form from fresh values.
 */
export function HeaderForm({ permit, editable }: { readonly permit: Permit; readonly editable: boolean }): JSX.Element {
  return (
    <section aria-labelledby="pp-header-title" className="pp-section">
      <Title order={2} size="h4" id="pp-header-title">
        {t('permits.page.header.title')}
      </Title>
      {editable ? <EditableHeader key={permit.rowVersion} permit={permit} /> : <ReadOnlyHeader permit={permit} />}
    </section>
  );
}
