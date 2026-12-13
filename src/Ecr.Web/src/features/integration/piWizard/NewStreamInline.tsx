import { useState, type JSX } from 'react';
import { Button, Group, Select, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { MethodologyDto } from '@/api/types';
import { createCalcSubjectStream, streamKeys } from '@/features/calcSubjects/api';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { problemText } from '@/shared/ui/problemText';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { fetchPiStreamFromRoles } from '../piWizardApi';
import { InlineCreateFrame, refusalKey, refusedField, StopEsc } from './InlineCreateFrame';
import { codeOf, newStreamBody, newStreamMissing, type NewStreamForm } from './inlineCreateModel';

/** Сервер: код потоку зайнятий. */
const CodeTakenKey = 'err.ECR-CALC-0409.calcSubjectCodeTaken';

/**
 * «+ New stream» на кроці 3 (варіант A): назва, код і НАЯВНА методологія (людина 13.12: методологію не створюємо тут).
 * «Create» заводить сутність збору (та сама обіцянка, що в «Create» і «Read months» майстра — другої сутності не буде),
 * бере поля потоку з ролей кроку 2 (`GET /sources/{id}/stream-config`) і створює потік (`POST /calc-subjects/streams`).
 * Новий потік вибирається в полі «Stream», решта стану майстра — без змін.
 *
 * Право — те саме, що в редакторі потоків: `Integration.Manage` і `Calculation.ManageSourceBinding` (без них варіант A
 * вимкнений ще на картці); відмову сервера видно тут же, у формі.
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
  /** Заводить сутність збору з колонками кроку 2 (або повертає вже заведену). */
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
    queryKey: streamKeys.methodologies(),
    queryFn: () => apiFetch<MethodologyDto[]>('/api/v1/methodologies'),
  });

  const create = useMutation({
    meta: { handled: true },
    mutationFn: async () => {
      const entityId = await ensureEntity();
      const roles = await fetchPiStreamFromRoles(entityId);

      return createCalcSubjectStream(newStreamBody(roles, form));
    },
    onSuccess: async (stream) => {
      // Новий потік має з'явитися в переліку до вибору — інакше поле показало б голий Id.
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
