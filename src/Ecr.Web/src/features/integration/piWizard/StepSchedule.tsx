import type { JSX, ReactNode } from 'react';
import { Paper, Select, SimpleGrid, Stack, Table, Text, Title } from '@mantine/core';
import { DateInput } from '@/shared/dates/DateInputWithStyles';
import { formatDateOnly, parseDateOnly } from '@/shared/format';
import { t } from '@/shared/i18n';
import { lookbackCapped, MaxLookbackDays, type ReadEvery } from './wizardModel';

/** Вибір кроку 4. */
export interface ScheduleState {
  readonly every: ReadEvery;
  /** «Завантажити історію з» — дата `yyyy-mm-dd`. */
  readonly historyFrom: string;
}

/** Перше число поточного року — як у макеті (01.01.2026). */
export function defaultSchedule(now: Date = new Date()): ScheduleState {
  return { every: 'Hourly', historyFrom: `${String(now.getFullYear())}-01-01` };
}

/**
 * Крок 4 «Schedule and check» (екран 5): частота читання, з якої дати брати історію, що з погодженими місяцями і
 * перерахунком; праворуч — пробне читання (`testRead`, нічого не зберігає).
 */
export function StepSchedule({
  state,
  onState,
  testRead,
}: {
  readonly state: ScheduleState;
  readonly onState: (state: ScheduleState) => void;
  readonly testRead: ReactNode;
}): JSX.Element {
  return (
    <SimpleGrid cols={2} spacing="md" data-wizard-schedule="">
      <Paper withBorder p="md" radius="md">
        <Stack gap="sm">
          <Title order={3} size="h5" fw={500}>
            {t('piWizard.schedule')}
          </Title>
          <Table variant="vertical" withRowBorders={false} verticalSpacing={6} layout="fixed">
            <Table.Tbody>
              <Table.Tr>
                <Table.Th w={160} bg="transparent">
                  <Text size="sm" c="dimmed">
                    {t('piWizard.read')}
                  </Text>
                </Table.Th>
                <Table.Td>
                  <Select
                    size="xs"
                    aria-label={t('piWizard.read')}
                    allowDeselect={false}
                    data={[
                      { value: 'Hourly', label: t('piWizard.everyHour') },
                      { value: 'Daily', label: t('piWizard.everyDay') },
                      { value: 'Manual', label: t('piWizard.byHand') },
                    ]}
                    value={state.every}
                    onChange={(value) => onState({ ...state, every: (value ?? 'Hourly') as ReadEvery })}
                    data-wizard-every=""
                  />
                </Table.Td>
              </Table.Tr>
              <Table.Tr>
                <Table.Th bg="transparent">
                  <Text size="sm" c="dimmed">
                    {t('piWizard.historyFrom')}
                  </Text>
                </Table.Th>
                <Table.Td>
                  <DateInput
                    size="xs"
                    miw={160}
                    aria-label={t('piWizard.historyFrom')}
                    value={parseDateOnly(state.historyFrom)}
                    disabled={state.every === 'Manual'}
                    onChange={(next) => onState({ ...state, historyFrom: formatDateOnly(next) ?? state.historyFrom })}
                    data-wizard-history-from=""
                  />
                  {state.every !== 'Manual' && lookbackCapped(state.historyFrom) && (
                    <Text size="xs" c="statusWarning" mt="xs" data-wizard-lookback-capped="">
                      {t('piWizard.lookbackCapped', { days: String(MaxLookbackDays) })}
                    </Text>
                  )}
                </Table.Td>
              </Table.Tr>
              <Table.Tr>
                <Table.Th bg="transparent">
                  <Text size="sm" c="dimmed">
                    {t('piWizard.approvedMonths')}
                  </Text>
                </Table.Th>
                <Table.Td>
                  <Text size="sm">{t('piWizard.approvedMonthsText')}</Text>
                </Table.Td>
              </Table.Tr>
              <Table.Tr>
                <Table.Th bg="transparent">
                  <Text size="sm" c="dimmed">
                    {t('piWizard.recalculation')}
                  </Text>
                </Table.Th>
                <Table.Td>
                  <Text size="sm">{t('piWizard.recalculationText')}</Text>
                </Table.Td>
              </Table.Tr>
            </Table.Tbody>
          </Table>
        </Stack>
      </Paper>
      <Paper withBorder p="md" radius="md" data-wizard-test-read="">
        <Stack gap="sm">
          <Title order={3} size="h5" fw={500}>
            {t('piWizard.testRead')}
          </Title>
          {testRead}
        </Stack>
      </Paper>
    </SimpleGrid>
  );
}
