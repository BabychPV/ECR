import type { JSX } from 'react';
import { Badge, Group, Skeleton, Text, Tooltip } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { CalcSubjectPipeline } from './api';
import { chainOf, type ChainKey, type ChainStep } from './streamModel';

export const Titles: Readonly<Record<ChainKey, () => string>> = {
  source: () => t('extcalc.step.source'),
  receive: () => t('extcalc.step.receive'),
  calc: () => t('extcalc.step.calc'),
  permit: () => t('extcalc.step.permit'),
  datasets: () => t('extcalc.step.datasets'),
};
export function stateText(state: ChainStep['state']): string {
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

/** Step state label for the tooltip; an unavailable step — «not available yet». */
export function stepLabel(step: ChainStep): string {
  return step.available ? stateText(step.state) : t('extcalc.notAvailable');
}

/** Machine marker of the state for tests and snapshots (not text for a human). */
function miniState(step: ChainStep): string {
  return step.available ? step.state : 'unavailable';
}

const Glyph: Readonly<Record<ChainStep['state'], string>> = {
  ok: '✓',
  zero: '0',
  idle: '–',
  warn: '!',
  off: '–',
  error: '✕',
  syncing: '…',
};
const GlyphColor: Readonly<Record<ChainStep['state'], string>> = {
  ok: 'gray',
  zero: 'statusError',
  idle: 'gray',
  warn: 'statusWarning',
  off: 'gray',
  error: 'statusError',
  syncing: 'gray',
};

/**
 * Mini-chain in the stream list: five compact state markers (glyph + tooltip + `aria-label`; colour is not the only carrier).
 * ⚠ Five full `PipelineStepBadge`s in a table row do not fit at 1366 px.
 */
export function MiniChain({
  pipeline,
  failed = false,
}: {
  readonly pipeline: CalcSubjectPipeline | undefined;
  readonly failed?: boolean;
}): JSX.Element {
  if (failed) {
    return (
      <Text span size="sm" c="dimmed" data-testid="extcalc-minichain-none" title={t('extcalc.notStream.title')}>
        —
      </Text>
    );
  }
  if (pipeline === undefined) return <Skeleton h={22} w={140} />;
  const chain = chainOf(pipeline);
  return (
    <Group
      gap="xs"
      wrap="nowrap"
      data-testid="extcalc-minichain"
      role="group"
      tabIndex={0}
      aria-label={`${t('extcalc.miniChain')}: ${chain.map((s) => `${Titles[s.key]()} ${stepLabel(s)}`).join('; ')}`}
    >
      {chain.map((s) => {
        const text = `${Titles[s.key]()}: ${stepLabel(s)}`;
        return (
          <Tooltip key={s.key} label={text}>
            <Badge
              size="sm"
              circle
              variant="light"
              color={s.available ? GlyphColor[s.state] : 'gray'}
              role="img"
              aria-label={text}
              data-mini-step={s.key}
              data-mini-state={miniState(s)}
            >
              {s.available ? Glyph[s.state] : '·'}
            </Badge>
          </Tooltip>
        );
      })}
    </Group>
  );
}
