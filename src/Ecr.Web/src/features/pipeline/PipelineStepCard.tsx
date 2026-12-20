import { useId, type JSX, type ReactNode } from 'react';
import { Alert, Group, Paper, Stack, Text, Title } from '@mantine/core';
import type { PipelineStep } from '@/features/pipeline/pipelineSteps';
import { PipelineStepBadge } from '@/features/pipeline/PipelineStepBadge';
import { formatNumber } from '@/shared/format/number';
import { t } from '@/shared/i18n';

/**
 * The frame of one pipeline step: number, name, what the step does, how many
 * real points come out of it and the step's own content (view or
 * editing by an existing component).
 *
 * ⛔ A step that narrowed the set to zero is highlighted by a frame AND the reason text:
 * color alone is not enough (`FR-14.16`, color is not the only carrier of meaning).
 */
export function PipelineStepCard({
  step,
  index,
  title,
  hint,
  zeroHint,
  children,
}: {
  readonly step: PipelineStep;
  readonly index: number;
  readonly title: string;
  readonly hint: string;

  /** What to check if the set narrowed to zero exactly here. */
  readonly zeroHint?: string | undefined;
  readonly children?: ReactNode;
}): JSX.Element {
  const narrowed = step.state === 'zero';

  // ⚠ A `<section>` without a name is not a landmark: a reader does not offer it in the
  // list of regions, and the five steps merge into one stream of text.
  const titleId = useId();

  return (
    <Paper
      component="section"
      aria-labelledby={titleId}
      withBorder
      p="md"
      data-step={step.key}
      data-narrowed={String(narrowed)}
      bd={narrowed ? '2px solid var(--ecr-danger)' : undefined}
    >
      <Stack gap="sm">
        <Group justify="space-between" wrap="nowrap" align="start">
          <Stack gap="xs">
            <Title order={2} size="h4" id={titleId}>
              {index}. {title}
            </Title>
            <Text size="sm" c="dimmed">
              {hint}
            </Text>
          </Stack>

          <Group gap="xs" wrap="nowrap">
            {step.points !== null && (
              <Text size="sm" fw={600} data-step-points={step.points}>
                {t('pipeline.points', { points: formatNumber(step.points) })}
              </Text>
            )}
            <PipelineStepBadge state={step.state} />
          </Group>
        </Group>

        {narrowed && zeroHint !== undefined && (
          <Alert color="statusError" title={t('pipeline.narrowedTitle')}>
            {zeroHint}
          </Alert>
        )}

        {children}
      </Stack>
    </Paper>
  );
}
