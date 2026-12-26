import type { JSX } from 'react';
import { Alert, Badge, Code, Group, Stack, Table, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { calcErrorCause } from '@/features/grid/calcError';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ResizableModal } from '@/shared/ui/ResizableModal';

/** Row steps in the current run (`D-565`). */
export type CalculationSteps = components['schemas']['CalculationStepsDto'];

/** One row step. */
export type CalculationStep = components['schemas']['CalculationStepDto'];

/** What to open: the `StepError` issue row. */
export interface StepTraceTarget {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tableInstanceId: number;
  readonly rowKey: string;
  /** Row label in the heading ("Row 6 · output "Y": #N/A"). */
  readonly label: string;
  /** The failed output code (from the issue) — shown first if there are no explicitly failed steps. */
  readonly stepCode: string | null;
  readonly methodologyId: number | null;
}

/**
 * `GET /api/v1/documents/{id}/calculation-steps` — row steps in the current run (`D-565`). Right `Calculation.View`.
 *
 * The address is written next to the call (this is how the server-action consumers guard finds it).
 */
export function getCalculationSteps(target: StepTraceTarget): Promise<CalculationSteps> {
  const query = new URLSearchParams({
    periodKey: String(target.periodKey),
    tableInstanceId: String(target.tableInstanceId),
    rowKey: target.rowKey,
  });

  return apiFetch<CalculationSteps>(
    `/api/v1/documents/${String(target.documentId)}/calculation-steps?${query.toString()}`,
  );
}

/** Steps worth showing: those that failed; without such — the output step from the issue. */
export function stepsToShow(steps: readonly CalculationStep[], stepCode: string | null): readonly CalculationStep[] {
  const failed = steps.filter((step) => step.failed);
  if (failed.length > 0) return failed;

  return steps.filter((step) => stepCode !== null && step.stepCode.toLowerCase() === stepCode.toLowerCase());
}

/**
 * ✎ D-565 (PERF-03): "which step failed and with which inputs" for a `StepError` row issue.
 *
 * ⚠ A minimal view, not a "Why this number?" drawer (FEATURE-HSE301-VIEW §10.3): the row's steps from the current run —
 * the expression, the error and the step inputs. No steps because the run did not record them — an honest message about disabled tracing,
 * not an empty table.
 */
export function StepTraceModal({
  target,
  onClose,
}: {
  readonly target: StepTraceTarget | null;
  readonly onClose: () => void;
}): JSX.Element {
  const steps = useQuery({
    queryKey: [
      'document',
      target?.documentId,
      target?.periodKey,
      'calculation-steps',
      target?.tableInstanceId,
      target?.rowKey,
    ],
    queryFn: () => getCalculationSteps(target!),
    enabled: target !== null,
  });

  return (
    <ResizableModal
      opened={target !== null}
      onClose={onClose}
      title={target === null ? '' : t('document.stepTrace.title', { row: target.label })}
      size="lg"
      sizeKey="stepTrace"
    >
      <AsyncBoundary<CalculationSteps>
        isPending={steps.isPending}
        error={steps.error}
        data={steps.data}
        skeleton="table"
        onRetry={() => void steps.refetch()}
      >
        {(data) => {
          const shown = stepsToShow(data.steps, target?.stepCode ?? null);
          const notRecorded =
            target?.methodologyId !== null &&
            target?.methodologyId !== undefined &&
            (data.notRecordedMethodologyIds ?? []).includes(target.methodologyId);

          if (shown.length === 0) {
            return (
              <Alert color="statusInfo" data-testid="step-trace-none">
                {t(notRecorded ? 'document.stepTrace.notRecorded' : 'document.stepTrace.noSteps')}
              </Alert>
            );
          }

          return (
            <Stack gap="md" data-testid="step-trace-steps">
              {shown.map((step) => (
                <Stack key={step.id} gap="xs" data-testid="step-trace-step">
                  <Group gap="xs">
                    <Text fw={600} size="sm">
                      {step.stepCode}
                    </Text>
                    {step.error !== null && step.error !== undefined && (
                      <Badge color={step.failed ? 'statusError' : 'gray'} variant="light">
                        {step.error}
                      </Badge>
                    )}
                    {step.value !== null && step.value !== undefined && (
                      <Text size="sm" c="dimmed">
                        = {step.value}
                      </Text>
                    )}
                  </Group>
                  {/* ✎ docvalue-missing-message: #N/A from DOCVALUE — the human reason (the same text as in the issues card). */}
                  {step.error === '#N/A' && /DOCVALUE\s*\(/i.test(step.expression ?? '') && (
                    <Text size="sm" data-testid="step-trace-source-cause">
                      {t('inspector.issues.calc.hse400.why')}
                    </Text>
                  )}
                  {step.error !== null && step.error !== undefined && step.miss !== null && step.miss !== undefined && (
                    <Text size="sm" data-testid="step-trace-not-found">
                      {calcErrorCause(step.error, step.miss)}
                    </Text>
                  )}
                  {step.expression !== null && step.expression !== undefined && (
                    <Code block data-testid="step-trace-expression">
                      {step.expression}
                    </Code>
                  )}
                  {step.inputs.length > 0 ? (
                    <Table withTableBorder striped data-testid="step-trace-inputs">
                      <Table.Thead>
                        <Table.Tr>
                          <Table.Th>{t('document.stepTrace.input')}</Table.Th>
                          <Table.Th>{t('document.stepTrace.value')}</Table.Th>
                          <Table.Th>{t('document.stepTrace.unit')}</Table.Th>
                        </Table.Tr>
                      </Table.Thead>
                      <Table.Tbody>
                        {step.inputs.map((input, index) => (
                          <Table.Tr key={`${input.kind}:${input.code}:${String(index)}`}>
                            <Table.Td>
                              <Text size="sm" ff="monospace">
                                {input.code}
                              </Text>
                            </Table.Td>
                            <Table.Td>{input.value ?? '—'}</Table.Td>
                            <Table.Td>{input.unit ?? ''}</Table.Td>
                          </Table.Tr>
                        ))}
                      </Table.Tbody>
                    </Table>
                  ) : (
                    <Text size="xs" c="dimmed">
                      {t('document.stepTrace.noInputs')}
                    </Text>
                  )}
                </Stack>
              ))}
              {data.truncated && (
                <Text size="xs" c="dimmed">
                  {t('document.stepTrace.truncated')}
                </Text>
              )}
            </Stack>
          );
        }}
      </AsyncBoundary>
    </ResizableModal>
  );
}
