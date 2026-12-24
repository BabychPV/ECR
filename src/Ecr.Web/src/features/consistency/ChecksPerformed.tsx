import { useId, type JSX } from 'react';
import { Badge, Group, Paper, SimpleGrid, Text, Title, UnstyledButton } from '@mantine/core';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { ruleLabel } from './consistencyRules';

/** Summary of one rule of the last run (`GET /consistency/summary` → `lastRun.checks`). */
export type ConsistencyCheckTally = components['schemas']['ConsistencyCheckTally'];

interface ChecksPerformedProps {
  /** Rules of the last completed run in server order. */
  readonly checks: readonly ConsistencyCheckTally[];

  /** Rule code from the page filter; `null` — all. */
  readonly active: string | null;

  /** A click on a rule — filters the journal by it (a repeated click clears the filter). */
  readonly onSelect: (ruleCode: string | null) => void;
}

/**
 * "Checks of the last run": each rule by its human name, with the number of findings.
 *
 * ⛔ Audit 24.11: "0 / 0 / 0" in the band did not say WHAT exactly was checked, and a person could not tell "the check found
 * nothing" from "the check looked at nothing". Now every rule of the pass is visible: found N, skipped (condition
 * disabled) or checked partially (hit the ceiling — the rule's old findings are not deleted).
 */
export function ChecksPerformed({ checks, active, onSelect }: ChecksPerformedProps): JSX.Element {
  const headingId = useId();

  return (
    <Paper withBorder p="sm" mb="sm" component="section" aria-labelledby={headingId} data-checks-performed>
      <Title order={2} size="h6" id={headingId} mb="xs">
        {t('consistency.checks.title', { count: String(checks.length) })}
      </Title>
      <SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }} spacing="xs" verticalSpacing="xs" role="list">
        {checks.map((check) => {
          const selected = active === check.ruleCode;
          return (
            <div key={check.ruleCode} role="listitem" data-rule={check.ruleCode}>
              <UnstyledButton
                onClick={() => onSelect(selected ? null : check.ruleCode)}
                aria-pressed={selected}
                w="100%"
                px="xs"
                bg={selected ? 'var(--mantine-primary-color-light)' : 'transparent'}
                fw={selected ? 600 : 400}
              >
                <Group gap="xs" wrap="nowrap" justify="space-between">
                  <Text size="sm" lineClamp={2}>
                    {ruleLabel(check.ruleCode)}
                  </Text>
                  <CheckState check={check} />
                </Group>
              </UnstyledButton>
            </div>
          );
        })}
      </SimpleGrid>
    </Paper>
  );
}

/** Rule state: guaranteed by a database key (`skipped` yet `complete`: nothing to read) / skipped / partial / number of findings. */
function CheckState({ check }: { readonly check: ConsistencyCheckTally }): JSX.Element {
  if (check.skipped) {
    return (
      <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
        {check.complete ? t('consistency.checks.guaranteed') : t('consistency.checks.skipped')}
      </Text>
    );
  }

  return (
    <Group gap="xs" wrap="nowrap">
      {!check.complete && (
        <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
          {t('consistency.checks.partial')}
        </Text>
      )}
      <Badge
        size="sm"
        variant="light"
        color={check.found > 0 ? 'statusWarning' : 'gray'}
        aria-label={t('consistency.checks.found', { count: String(check.found) })}
      >
        {check.found}
      </Badge>
    </Group>
  );
}
