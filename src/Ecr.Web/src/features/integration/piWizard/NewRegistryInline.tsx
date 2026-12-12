import { useMemo, useRef, useState, type JSX } from 'react';
import { Button, Group, Table, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto } from '@/api/types';
import { createRegistry } from '@/features/registries/api';
import { saveAndPublishRegistryDefinition } from '@/features/registries/registryDraft';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { dataTypeLabel } from '@/features/templates/enumLabels';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { problemText } from '@/shared/ui/problemText';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { InlineCreateFrame, refusalKey, StopEsc } from './InlineCreateFrame';
import { codeOf, EcrCodePattern, plannedRegistryFields, registryFieldsByColumn } from './inlineCreateModel';
import type { WizardColumn } from './wizardModel';

/** Сервер: код довідника зайнятий (`…Hidden` — зайнятий довідником, якого читач не бачить). */
const CodeTakenKeys = ['err.ECR-REG-4091.registryCodeTaken', 'err.ECR-REG-4091.registryCodeTakenHidden'];

/** Довідник заведено, опис ще ні: повтор «Create» не заводить його вдруге. */
interface CreatedContainer {
  readonly id: number;
  readonly code: string;
  readonly definitionVersion: number;
}

/**
 * «+ New registry» на кроці 3 (варіант B): назва й код; поля — з обраних колонок кроку 2 (Key — ключове поле). «Create» —
 * наявні дії конструктора довідників: `POST /registries` (контейнер) і `PUT /registries/{code}/definition` (поля, одразу
 * опубліковано). Новий довідник вибирається в полі «Registry», колонки — зіставлені з його полями.
 *
 * Права — ті самі, що в конструкторі: `Registry.EditDefinition` і `Registry.Publish` (без них пункту немає); відмову
 * сервера видно тут же, у формі.
 */
export function NewRegistryInline({
  columns,
  suggestedCode,
  suggestedName,
  onCreated,
  onCancel,
}: {
  readonly columns: readonly WizardColumn[];
  readonly suggestedCode: string;
  readonly suggestedName: string;
  readonly onCreated: (registryDefId: number, fields: Record<string, number | null>) => void;
  readonly onCancel: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [code, setCode] = useState(() => codeOf(suggestedCode, 'Registry'));
  const [name, setName] = useState(suggestedName);
  const planned = useMemo(() => plannedRegistryFields(columns), [columns]);
  const container = useRef<CreatedContainer | null>(null);

  const create = useMutation({
    meta: { handled: true },
    mutationFn: async () => {
      if (container.current === null) {
        const created = await createRegistry({ code: code.trim(), nameL10n: { en: name.trim() }, isTemporal: false });
        container.current = { id: created.id, code: created.code, definitionVersion: created.definitionVersion ?? 1 };
      }
      const { id, code: registryCode, definitionVersion } = container.current;
      await saveAndPublishRegistryDefinition(
        registryCode,
        {
          fields: planned.map((item) => item.field),
          rules: [],
          keys: null,
          reason: t('piWizard.newRegistryReason', { name: suggestedCode }),
        },
        definitionVersion,
      );
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.all() });
      const list = await queryClient.fetchQuery({
        queryKey: queryKeys.registries.list(),
        queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
      });
      const registry = list.find((candidate) => candidate.id === id);

      return { id, fields: registry === undefined ? {} : registryFieldsByColumn(registry, planned) };
    },
    onSuccess: ({ id, fields }) => onCreated(id, fields),
  });
  const loading = usePendingLoading(create.isPending);

  const key = refusalKey(create.error);
  const codeTaken = key !== null && CodeTakenKeys.includes(key);
  const codeInvalid = code.trim().length > 0 && !EcrCodePattern.test(code.trim());
  const codeError = codeInvalid
    ? t('piWizard.newRegistryCodeInvalid')
    : codeTaken
      ? problemText(create.error).detail ?? problemText(create.error).title
      : undefined;
  const missing = [
    ...(name.trim().length === 0 ? [t('piWizard.newRegistryName')] : []),
    ...(code.trim().length === 0 ? [t('piWizard.newRegistryCode')] : []),
  ];
  // Довідник уже заведено — код і назву не змінити (повтор лише дописує поля).
  const containerMade = container.current !== null;

  return (
    <InlineCreateFrame title={t('piWizard.newRegistryTitle')} onCancel={onCancel} testId="registry">
      <Text size="xs" c="dimmed">
        {t('piWizard.newRegistryHint')}
      </Text>
      <Group gap="md" align="flex-start" grow>
        <TextInput
          size="xs"
          required
          label={t('piWizard.newRegistryName')}
          value={name}
          disabled={containerMade}
          onChange={(event) => setName(event.currentTarget.value)}
          data-autofocus
          data-wizard-new-registry-name=""
          {...StopEsc}
        />
        <TextInput
          size="xs"
          required
          label={t('piWizard.newRegistryCode')}
          value={code}
          disabled={containerMade}
          error={codeError}
          onChange={(event) => setCode(event.currentTarget.value)}
          data-wizard-new-registry-code=""
          {...StopEsc}
        />
      </Group>
      <Table verticalSpacing={4} data-wizard-new-registry-fields={planned.length}>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('piWizard.colPiAttribute')}</Table.Th>
            <Table.Th>{t('piWizard.newRegistryFieldCode')}</Table.Th>
            <Table.Th>{t('piWizard.newRegistryFieldType')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {planned.map((item) => (
            <Table.Tr key={item.column} data-wizard-new-registry-field={item.field.code}>
              <Table.Td>
                <Text size="sm">{item.column}</Text>
              </Table.Td>
              <Table.Td>
                <Text size="sm">
                  {item.field.isKey ? t('piWizard.newRegistryKeyField', { code: item.field.code }) : item.field.code}
                </Text>
              </Table.Td>
              <Table.Td>
                <Text size="sm" c="dimmed">
                  {dataTypeLabel(item.field.dataType)}
                </Text>
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      {create.isError && !codeTaken && <ErrorAlert error={create.error} />}
      <StillNeeded fields={missing} />
      <Group justify="flex-end" gap="xs">
        <Button size="xs" variant="default" onClick={onCancel} disabled={create.isPending} data-wizard-new-registry-cancel="" {...StopEsc}>
          {t('common.cancel')}
        </Button>
        <Button
          size="xs"
          disabled={missing.length > 0 || codeInvalid}
          loading={loading}
          onClick={() => {
            if (!create.isPending) create.mutate();
          }}
          data-wizard-new-registry-create=""
          {...StopEsc}
        >
          {t('piWizard.newRegistryCreate')}
        </Button>
      </Group>
    </InlineCreateFrame>
  );
}
