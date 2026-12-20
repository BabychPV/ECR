import type { JSX } from 'react';
import { Alert, Badge, Stack, Switch, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { MethodologyTraceStepsDto } from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { showApiError, showDone } from '@/shared/ui/notify';
import { methodologyTraceSteps, saveMethodologyTraceSteps } from './api';
import { MethodologySection } from './MethodologySection';

/**
 * Methodology flag "trace intermediate steps" (`D-565`, audit PERF-03).
 *
 * ⛔ Off by default, and the screen must SAY so rather than stay silent: while the flag is off, methodology runs do not
 * write trace steps (`calc.CalculationStep`), so there is no "how it was calculated" explanation for numbers of that time. Numbers and
 * inputs do not depend on the flag — that is why it sits on the methodology, not on the version, and is enabled without a draft or publication.
 *
 * ⚠ The right is `Calculation.EditFormula` (what edits methodologies); without it the switch only shows the state.
 */
export function MethodologyTraceStepsPanel({
  methodologyId,
  editable,
}: {
  readonly methodologyId: number;
  readonly editable: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const traceSteps = useQuery({
    queryKey: queryKeys.methodologies.traceSteps(methodologyId),
    queryFn: () => methodologyTraceSteps(methodologyId),
  });

  const save = useMutation({
    mutationFn: (enabled: boolean) => saveMethodologyTraceSteps(methodologyId, { enabled }),
    onSuccess: (saved) => {
      queryClient.setQueryData(queryKeys.methodologies.traceSteps(methodologyId), saved);
      showDone(t(saved.traceSteps ? 'methodologies.traceSteps.savedOn' : 'methodologies.traceSteps.savedOff'));
    },
    onError: showApiError,
  });

  const enabled = traceSteps.data?.traceSteps;
  const look = badgeLook(enabled === true ? 'info' : 'neutral');

  return (
    <MethodologySection
      sectionId="traceSteps"
      title={t('methodologies.traceSteps.title')}
      defaultExpanded={false}
      actions={
        enabled !== undefined && (
          // ⚠ The state is visible even in a collapsed section: "off" is the most frequent answer to "why are there no steps".
          <Badge
            variant="outline"
            // ⚠ StatusBadge tones (`badgeLook`): grey Mantine (light/outline) on the section header background did not pass axe color-contrast.
            c={look.text}
            bg={look.bg}
            bd={`1px solid ${look.border}`}
            data-testid="trace-steps-state"
          >
            {t(enabled ? 'methodologies.traceSteps.on' : 'methodologies.traceSteps.off')}
          </Badge>
        )
      }
    >
      <AsyncBoundary<MethodologyTraceStepsDto>
        isPending={traceSteps.isPending}
        error={traceSteps.error}
        data={traceSteps.data}
        skeleton="table"
        onRetry={() => void traceSteps.refetch()}
      >
        {/* ⚠ An empty response (null) is treated as "off", not a TypeError: without this the error boundary repeated the render endlessly. */}
        {(state) => (
          <Stack gap="sm">
            <Text size="sm" c="dimmed">
              {t('methodologies.traceSteps.hint')}
            </Text>

            <Switch
              label={t('methodologies.traceSteps.label')}
              checked={state?.traceSteps === true}
              disabled={!editable || save.isPending}
              onChange={(event) => {
                if (save.isPending) return;
                save.mutate(event.currentTarget.checked);
              }}
            />

            {state?.traceSteps !== true && (
              <Alert color="statusInfo" data-testid="trace-steps-off-note">
                {t('methodologies.traceSteps.offNote')}
              </Alert>
            )}

            {!editable && (
              <Text size="xs" c="dimmed">
                {t('methodologies.traceSteps.readOnly')}
              </Text>
            )}
          </Stack>
        )}
      </AsyncBoundary>
    </MethodologySection>
  );
}
