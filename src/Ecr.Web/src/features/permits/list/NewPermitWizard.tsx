import { Suspense, useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, Text, TextInput } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatDate } from '@/shared/format';
import { language, t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { KeyValue } from '@/shared/ui/KeyValue';
import { showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { Wizard, type WizardStep } from '@/shared/ui/Wizard';
import { getPermitType } from '../api/typesApi';
import type { PermitType, PermitTypeListItem } from '../api/types';
import { FurtherFields } from '../permit/FurtherFields';
import { furtherErrors, type FurtherField, type FurtherValues } from '../permit/furtherModel';
import { localName, PermitLocationMax, PermitNumberMax } from '../permit/names';
import { isFieldSetChanged } from '../lib/lifecycleText';
import { permitKeys } from '../permit/permitQueries';
import { typeName, tablesText } from '../types/typesListModel';
import { useAllPermitTypes } from '../types/useTypes';
import {
  checkDetails,
  checkType,
  initialData,
  lastValidDay,
  publishedTypes,
  toRequest,
  type NewPermitData,
  type NewPermitProblem,
} from './newPermitModel';
import { permitHref } from './permitsListModel';
import { useCreatePermit } from './usePermits';
import './newPermit.css';
import { lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The date field is behind `import()`: `@mantine/dates` pulls in `dayjs`, which is needed only at the "Details" step (D-132).
 * Native `type="date"` is forbidden (D15-09): it takes its format from the OS.
 */
const DateOnlyInput = lazyPart(async () => ({
  default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput,
}));

const NumberField = 'permit-number';

export interface NewPermitWizardProps {
  readonly opened: boolean;
  readonly onClose: () => void;
}

/** [caption under the field, sentence in the step banner] per case. */
function problemTexts(problem: NewPermitProblem): readonly [string | null, string] {
  switch (problem) {
    case 'typeRequired':
      return [null, t('permits.list.wizard.typeRequired')];
    case 'numberRequired':
      return [t('permits.list.wizard.numberRequired'), t('permits.list.wizard.numberRequiredText')];
    case 'datesRequired':
      return [null, t('permits.list.wizard.datesRequired')];
    case 'validityOrder':
      return [null, t('permits.list.wizard.validityOrder')];
  }
}

function TypePick({
  types,
  value,
  onChange,
}: {
  readonly types: readonly PermitTypeListItem[];
  readonly value: string;
  readonly onChange: (code: string) => void;
}): JSX.Element {
  const lang = language();

  return (
    <fieldset className="pm-typepick" data-testid="permit-type-pick">
      <legend>{t('permits.list.wizard.type')}</legend>
      {types.map((item) => {
        const ready = item.status === 'Published';
        const id = `permit-type-${item.code}`;

        return (
          <label key={item.code} htmlFor={id} className="pm-typepick-item" data-checked={value === item.code} data-disabled={!ready}>
            <input
              id={id}
              type="radio"
              name="permit-type"
              value={item.code}
              checked={value === item.code}
              disabled={!ready}
              onChange={() => onChange(item.code)}
            />
            <span>
              <span>{typeName(item, lang)}</span>
              <span className="pm-typepick-hint">
                {ready ? tablesText(item, lang) : t('permits.list.wizard.notPublished')}
              </span>
            </span>
          </label>
        );
      })}
    </fieldset>
  );
}

const typeQuery = (code: string) => ({ queryKey: permitKeys.type(code), queryFn: () => getPermitType(code) });

/** Only what the server would refuse without: the rest is filled in on the page of the permit. */
const offeredOf = (type: PermitType | undefined): readonly FurtherField[] => type?.furtherFields.filter((field) => field.isRetired !== true) ?? [];
const requiredOf = (type: PermitType | undefined): readonly FurtherField[] => offeredOf(type).filter((field) => field.required);

/** The required header fields without a role of the chosen type, and how many optional ones wait on the permit page. */
function RequiredFields({
  typeCode,
  values,
  checked,
  onChange,
}: {
  readonly typeCode: string;
  readonly values: FurtherValues;
  readonly checked: boolean;
  readonly onChange: (values: FurtherValues) => void;
}): JSX.Element | null {
  const type = useQuery(typeQuery(typeCode));
  if (type.isError) {
    return (
      <Group role="alert" gap="sm" mt="md">
        <Text size="sm">{problemText(type.error).title}</Text>
        <Button size="xs" variant="default" onClick={() => void type.refetch()}>
          {t('common.retry')}
        </Button>
      </Group>
    );
  }
  const required = requiredOf(type.data);
  const optional = offeredOf(type.data).length - required.length;

  return (
    <Stack gap="sm" mt="md">
      {required.length > 0 && (
        <FurtherFields
          fields={required}
          values={values}
          errors={checked ? furtherErrors(required, values) : {}}
          onChange={(code, value) => onChange({ ...values, [code]: value })}
        />
      )}
      {optional > 0 && (
        <Text size="sm" c="dimmed">
          {t('permits.further.optionalLater', { count: optional })}
        </Text>
      )}
    </Stack>
  );
}

/** The wizard itself; mounted only after the type list has arrived (the initial choice depends on it). */
function WizardBody({
  opened,
  types,
  onClose,
}: NewPermitWizardProps & { readonly types: readonly PermitTypeListItem[] }): JSX.Element {
  const navigate = useNavigate();
  const create = useCreatePermit();
  const queryClient = useQueryClient();
  const askedFor = (code: string): readonly FurtherField[] => requiredOf(queryClient.getQueryData<PermitType>(permitKeys.type(code)));
  const applying = usePendingLoading(create.isPending);
  const lang = language();
  const [numberError, setNumberError] = useState<string | null>(null);
  const [discarding, setDiscarding] = useState(false);
  const [fieldsChecked, setFieldsChecked] = useState(false);
  const published = publishedTypes(types);

  const steps: readonly WizardStep<NewPermitData>[] = [
    {
      id: 'kind',
      label: t('permits.list.wizard.stepType'),
      hint: t('permits.list.wizard.typeHint'),
      validate: (data) => {
        const problem = checkType(data, types);

        return problem === null ? null : { message: problemTexts(problem)[1], focus: 'input[name="permit-type"]' };
      },
      render: ({ data, update }) =>
        published.length === 0 ? (
          <Text size="sm">{t('permits.list.wizard.noTypes')}</Text>
        ) : (
          <TypePick
            types={types}
            value={data.type}
            onChange={(code) => {
              setFieldsChecked(false);
              void queryClient.prefetchQuery(typeQuery(code));
              update({ type: code, fields: {} });
            }}
          />
        ),
    },
    {
      id: 'head',
      label: t('permits.list.wizard.stepDetails'),
      hint: t('permits.list.wizard.detailsHint'),
      validate: (data) => {
        const problem = checkDetails(data);
        if (problem === null) {
          setNumberError(null);
          if (queryClient.getQueryData(permitKeys.type(data.type)) === undefined) return { message: t('permits.list.wizard.loading') };
          const wrong = Object.keys(furtherErrors(askedFor(data.type), data.fields)).length;
          setFieldsChecked(wrong > 0);

          return wrong === 0 ? null : { message: t('permits.further.correct', { count: wrong }) };
        }
        const [field, banner] = problemTexts(problem);
        setNumberError(problem === 'numberRequired' ? field : null);

        return {
          message: banner,
          ...(problem === 'numberRequired' ? { focus: `input[name="${NumberField}"]` } : {}),
        };
      },
      render: ({ data, update }) => (
        <>
          <div className="pm-newpermit-grid">
            <TextInput
              name={NumberField}
              label={t('permits.list.wizard.number')}
              required
              maxLength={PermitNumberMax}
              value={data.number}
              error={numberError}
              onChange={(event) => {
                const value = event.currentTarget.value;
                setNumberError(null);
                update({ number: value });
              }}
            />
            <TextInput
              name="permit-location"
              label={t('permits.list.wizard.location')}
              maxLength={PermitLocationMax}
              value={data.location}
              onChange={(event) => update({ location: event.currentTarget.value })}
            />
            <Suspense fallback={null}>
              <DateOnlyInput
                label={t('permits.list.wizard.validFrom')}
                clearable={false}
                value={data.validFrom}
                onChange={(value) => update({ validFrom: value })}
              />
              <DateOnlyInput
                label={t('permits.list.wizard.validTo')}
                description={t('permits.list.wizard.validToHint')}
                clearable={false}
                value={data.validTo}
                onChange={(value) => update({ validTo: value })}
              />
            </Suspense>
          </div>
          <RequiredFields typeCode={data.type} values={data.fields} checked={fieldsChecked} onChange={(fields) => update({ fields })} />
        </>
      ),
    },
  ];

  return (
    <>
    <Wizard<NewPermitData>
      opened={opened}
      title={t('permits.list.wizard.title')}
      initialData={initialData(new Date())}
      steps={steps}
      labels={{ back: t('wizard.back'), next: t('wizard.next'), review: t('wizard.review') }}
      reviewText={t('permits.list.wizard.review')}
      applyLabel={t('permits.list.wizard.apply')}
      isApplying={applying}
      summary={(data) => {
        const picked = types.find((item) => item.code === data.type);

        return (
          <KeyValue
            items={[
              { label: t('permits.list.wizard.sumType'), value: picked === undefined ? data.type : typeName(picked, lang) },
              { label: t('permits.list.wizard.sumNumber'), value: data.number.trim() },
              { label: t('permits.list.wizard.sumLocation'), value: data.location.trim() },
              { label: t('permits.list.wizard.sumValid'), value: `${formatDate(data.validFrom)} - ${formatDate(lastValidDay(data.validTo))}` },
              { label: t('permits.list.wizard.sumStarts'), value: t('permits.list.wizard.sumStartsValue') },
              ...askedFor(data.type)
                .filter((field) => field.dataType !== 'Bool')
                .map((field) => ({ label: localName(field.nameL10n) || field.code, value: data.fields[field.code] ?? '' })),
            ]}
          />
        );
      }}
      onApply={(data, api) => {
        if (create.isPending) return;
        create.mutate(toRequest(data, askedFor(data.type)), {
          onSuccess: (created) => {
            api.close();
            showDone(t('permits.list.done.created'));
            void navigate(permitHref(created.id));
          },
          onError: (error) => {
            // Server refusal (`4095` number taken, `0422`) — shown as catalog text in the step banner; the wizard stays.
            // The type has other fields now: read them again, so the step asks for them.
            if (isFieldSetChanged(error)) void queryClient.invalidateQueries({ queryKey: permitKeys.type(data.type), refetchType: 'all' });
            const shown = problemText(error);
            api.fail(shown.detail === null ? shown.title : `${shown.title}: ${shown.detail}`);
          },
        });
      }}
      onClose={onClose}
      // ✎ fx-live-fails-1210: Esc/backdrop/✕ with input ask "Discard changes?" (live 10.12) — the same `ConfirmModal`
      // and `dialog.*` keys as in `BindingWizard` and the shared shell; without input the `Wizard` closes at once.
      onExitUnsaved={() => {
        setDiscarding(true);

        return false;
      }}
    />
    <ConfirmModal
      opened={opened && discarding}
      title={t('dialog.discardTitle')}
      text={t('dialog.discardText')}
      verb={t('dialog.discard')}
      cancelLabel={t('dialog.keepEditing')}
      onConfirm={() => {
        setDiscarding(false);
        onClose();
      }}
      onClose={() => setDiscarding(false)}
    />
    </>
  );
}

/**
 * "New permit" wizard (PM-07; mockup `new-permit`): the "Type" step (published types as a list, unpublished ones
 * unavailable with an explanation), the "Details" step (number, location, validity), summary and "Create permit".
 * Success — a toast and a transition to the draft permit's page.
 */
export function NewPermitWizard({ opened, onClose }: NewPermitWizardProps): JSX.Element | null {
  const types = useAllPermitTypes();
  // ⚠ Here, not only in `Wizard`: while the types are loading, a "loading" modal is shown (focus in it), and the wizard
  // mounts when the call button is no longer focused — it could not remember it (PA-U-03).
  useRestoreFocus(opened);

  if (types.data !== undefined) return <WizardBody opened={opened} types={types.data} onClose={onClose} />;
  if (!opened) return null;

  return (
    <Modal opened onClose={onClose} title={t('permits.list.wizard.title')}>
      <Text size="sm" role={types.isError ? 'alert' : 'status'}>
        {types.isError ? problemText(types.error).title : t('permits.list.wizard.loading')}
      </Text>
      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose} data-autofocus>
          {t('common.cancel')}
        </Button>
        {types.isError ? <Button onClick={() => void types.refetch()}>{t('common.retry')}</Button> : null}
      </Group>
    </Modal>
  );
}
