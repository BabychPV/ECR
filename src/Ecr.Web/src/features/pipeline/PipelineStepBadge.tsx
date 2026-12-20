import type { JSX } from 'react';
import { Badge } from '@mantine/core';
import type { PipelineStepState } from '@/features/pipeline/pipelineSteps';
import { t } from '@/shared/i18n';

/**
 * The pipeline step state badge is LOCAL, not `shared/ui/StatusBadge`.
 *
 * ⚠ The step state is computed by the CLIENT (`pipelineSteps.ts`), it is not a server `enum`
 * member, so it does not belong to the shared badge's `kind × state` table; and
 * `shared/ui/**` is a hot file that this task does not touch. The color tokens are the
 * same `statusWarning`/`statusError` of the theme as in `CollectionRunStateBadge`.
 *
 * ⛔ There is no green tone (`KIT.md` §1.3): the normal state is neutral.
 *
 * ⛔ The label — literal `t(...)` in each branch: the guard
 * `EndpointCoverageTests` sees a key from a variable as a dynamic call.
 */
function stateLabel(state: PipelineStepState): string {
  switch (state) {
    case 'ok':
      return t('pipeline.state.ok');
    case 'zero':
      return t('pipeline.state.zero');
    case 'idle':
      return t('pipeline.state.idle');
    case 'warn':
      return t('pipeline.state.warn');
    case 'off':
      return t('pipeline.state.off');
    case 'error':
      return t('pipeline.state.error');
    case 'syncing':
      return t('pipeline.state.syncing');
  }
}

const Colors: Readonly<Record<PipelineStepState, string>> = {
  ok: 'gray',
  zero: 'statusError',
  idle: 'gray',
  warn: 'statusWarning',
  off: 'gray',
  error: 'statusError',
  syncing: 'gray',
};

export function PipelineStepBadge({ state }: { readonly state: PipelineStepState }): JSX.Element {
  return (
    <Badge size="sm" miw="fit-content" variant="light" color={Colors[state]} data-step-state={state}>
      {stateLabel(state)}
    </Badge>
  );
}
