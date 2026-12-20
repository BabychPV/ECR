import { useState, type JSX } from 'react';
import { Button, Group, Select, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { MethodologyDto } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { problemText } from '@/shared/ui/problemText';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { createPiStream, fetchPiStreamFromRoles } from '../piWizardApi';
import { InlineCreateFrame, refusalKey, refusedField, StopEsc } from './InlineCreateFrame';
import { codeOf, newStreamBody, newStreamMissing, type NewStreamForm } from './inlineCreateModel';

/** Server: the stream code is taken. */
const CodeTakenKey = 'err.ECR-CALC-0409.calcSubjectCodeTaken';

/**
 * "+ New stream" in step 3 (variant A): name, code and an EXISTING methodology (human 13.12: we do not create a methodology here).
 * "Create" creates a collection entity (the same promise as in the wizard's "Create" and "Read months" — there will be no second entity),
 * takes the stream fields from the step 2 roles (`GET /sources/{id}/stream-config`) and creates the stream (`POST /calc-subjects/streams`).
 * The new stream is selected in the "Stream" field, the rest of the wizard state is unchanged.
 *
 * The right is the same as in the stream editor: `Integration.Manage` and `Calculation.ManageSourceBinding` (without them variant A
 * is disabled already on the card); a server refusal is visible right here, in the form.
 */
export function NewStreamInline({
  suggestedCode,
  suggestedName,
  ensureEntity,
  onCreated,
  onCancel,
}: {
  readonly suggestedCode: string;
  readonly suggestedName: string;
  /** Creates a collection entity with the step 2 columns (or returns the one already created). */
  readonly ensureEntity: () => Promise<number>;
  readonly onCreated: (calcSubjectId: number) => void;
  readonly onCancel: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [form, setForm] = useState<NewStreamForm>({
    code: codeOf(suggestedCode, 'Stream'),
    name: suggestedName,
    methodologyId: null,
  });
  const methodologies = useQuery({
    queryKey: queryKeys.methodologies.list(),
    queryFn: () => apiFetch<MethodologyDto[]>('/api/v1/methodologies'),
  });

  const create = useMutation({
    meta: { handled: true },
    mutationFn: async () => {
      const entityId = await ensureEntity();
      const roles = await fetchPiStreamFromRoles(entityId);

      return createPiStream(newStreamBody(roles, form));
    },
    onSuccess: async (stream) => {
      // The new stream must appear in the list before selection — otherwise the field would show a bare Id.
      await queryClient.invalidateQueries({ queryKey: queryKeys.calcSubjects.all() });
      if (stream.id !== null) onCreated(stream.id);
    },
  });
  const loading = usePendingLoading(create.isPending);

  const field = refusedField(create.error);
  const codeError =
    refusalKey(create.error) === CodeTakenKey || field === 'code' ? problemText(create.error).detail ?? problemText(create.error).title : undefined;
  const nameError = field === 'name' ? problemText(create.error).detail ?? problemText(create.error).title : undefined;
  const methodologyError =
    field === 'methodologyid' ? problemText(create.error).detail ?? problemText(create.error).title : undefined;
  const shownInline = codeError !== undefined || nameError !== undefined || methodologyError !== undefined;
  const missing = newStreamMissing(form);
  const labels = { code: t('piWizard.newStreamCode'), name: t('piWizard.newStreamName'), methodology: t('piWizard.newStreamMethodology') };

  return (
    <InlineCreateFrame title={t('piWizard.newStreamTitle')} onCancel={onCancel} testId="stream">
      <Text size="xs" c="dimmed">
        {t('piWizard.newStreamHint')}
      </Text>
      <Group gap="md" align="flex-start" grow>
        <TextInput
          size="xs"
          required
          label={labels.name}
          value={form.name}
          error={nameError}
          onChange={(event) => setForm({ ...form, name: event.currentTarget.value })}
          data-autofocus
          data-wizard-new-stream-name=""
          {...StopEsc}
        />
        <TextInput
          size="xs"
          required
          label={labels.code}
          value={form.code}
          error={codeError}
          onChange={(event) => setForm({ ...form, code: event.currentTarget.value })}
          data-wizard-new-stream-code=""
          {...StopEsc}
        />
        <Select
          size="xs"
          required
          searchable
          label={labels.methodology}
          placeholder={t('piWizard.newStreamMethodologyPick')}
          data={(methodologies.data ?? []).map((methodology) => {
            const name = localized(methodology.nameL10n);

            return { value: String(methodology.id), label: name.length > 0 ? `${methodology.code} — ${name}` : methodology.code };
          })}
          value={form.methodologyId === null ? null : String(form.methodologyId)}
          onChange={(value) => setForm({ ...form, methodologyId: value === null ? null : Number(value) })}
          disabled={methodologies.isPending}
          error={methodologyError}
          nothingFoundMessage={t('piWizard.newStreamNoMethodology')}
          data-wizard-new-stream-methodology=""
          {...StopEsc}
        />
      </Group>
      {methodologies.isError && <ErrorAlert error={methodologies.error} onRetry={() => void methodologies.refetch()} />}
      {create.isError && !shownInline && <ErrorAlert error={create.error} />}
      <StillNeeded fields={missing.map((name) => labels[name])} />
      <Group justify="flex-end" gap="xs">
        <Button size="xs" variant="default" onClick={onCancel} disabled={create.isPending} data-wizard-new-stream-cancel="" {...StopEsc}>
          {t('common.cancel')}
        </Button>
        <Button
          size="xs"
          disabled={missing.length > 0}
          loading={loading}
          onClick={() => {
            if (!create.isPending) create.mutate();
          }}
          data-wizard-new-stream-create=""
          {...StopEsc}
        >
          {t('piWizard.newStreamCreate')}
        </Button>
      </Group>
    </InlineCreateFrame>
  );
}
