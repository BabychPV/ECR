import type { JSX } from 'react';
import { Button, Code, Group, Modal, Stack, Table, Text, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import { showApiError, showDone } from '@/shared/ui/notify';
import { contractColumnsText, contractSelectText, contractViewName, hasPermitSource } from './contractText';
import type { DatasetSpec } from './draftModel';

/**
 * Dataset contract for the report author (PLAN.md 6.3): the view name, columns with types and a `SELECT` template — all with copy
 * buttons.
 *
 * ⚠ Shows the ACTIVE revision, not the draft on screen: a report sees only what is published.
 */
export function DatasetContractDialog({
  opened,
  viewName,
  revision,
  spec,
  onClose,
}: {
  readonly opened: boolean;
  /** View name without a schema (`ds_<Code>`). */
  readonly viewName: string;
  readonly revision: number;
  /** Description of the active revision. */
  readonly spec: DatasetSpec;
  readonly onClose: () => void;
}): JSX.Element {
  const view = contractViewName(viewName);
  const select = contractSelectText(viewName, spec);

  // ⛔ `try`/`catch` — as in `ForbiddenPage`: on `http://` outside localhost there is no clipboard.
  const copy = async (text: string): Promise<void> => {
    try {
      await navigator.clipboard.writeText(text);
      showDone(t('reportDatasets.contract.copied'));
    } catch (failure) {
      showApiError(failure);
    }
  };

  return (
    <Modal opened={opened} onClose={onClose} size="lg" title={t('reportDatasets.contract.title', { revision })}>
      <Stack gap="md">
        <Text size="sm" c="dimmed">
          {t('reportDatasets.contract.lead')}
        </Text>

        <Group gap="xs" align="center">
          <Text size="sm">{t('reportDatasets.contract.view')}</Text>
          <Code>{view}</Code>
          <Button size="xs" variant="default" onClick={() => void copy(view)}>
            {t('reportDatasets.contract.copyView')}
          </Button>
        </Group>

        <Stack gap="xs">
          <Group justify="space-between" align="center">
            <Title order={3} size="h5">
              {t('reportDatasets.contract.columns', { count: spec.columns.length })}
            </Title>
            <Button size="xs" variant="default" onClick={() => void copy(contractColumnsText(spec))}>
              {t('reportDatasets.contract.copyColumns')}
            </Button>
          </Group>
          <Table.ScrollContainer minWidth={320} mah={240}>
            <Table withTableBorder verticalSpacing="xs">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th scope="col">{t('reportDatasets.contract.col.code')}</Table.Th>
                  <Table.Th scope="col">{t('reportDatasets.contract.col.kind')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {spec.columns.map((column) => (
                  <Table.Tr key={column.code}>
                    <Table.Th scope="row">{column.code}</Table.Th>
                    <Table.Td>{column.kind}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
          <Text size="xs" c="dimmed">
            {t('reportDatasets.contract.serviceHint')}
          </Text>
          {hasPermitSource(spec) && (
            <Text size="xs" c="dimmed">
              {t('reportDatasets.contract.permitStatus')}
            </Text>
          )}
        </Stack>

        <Stack gap="xs">
          <Group justify="space-between" align="center">
            <Title order={3} size="h5">
              {t('reportDatasets.contract.select')}
            </Title>
            <Button size="xs" variant="default" onClick={() => void copy(select)}>
              {t('reportDatasets.contract.copySelect')}
            </Button>
          </Group>
          <Code block mah={280} style={{ overflow: 'auto' }} data-dataset-contract-select="">
            {select}
          </Code>
        </Stack>

        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('reportDatasets.contract.close')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
