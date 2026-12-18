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

/** Підпис стану кроку для підказки; недоступний крок — «ще недоступно». */
export function stepLabel(step: ChainStep): string {
  return step.available ? stateText(step.state) : t('extcalc.notAvailable');
}

/** Машинна позначка стану для тестів і знімків (не текст для людини). */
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
 * Міні-ланцюг у списку потоків: п'ять компактних позначок станів (знак + підказка + `aria-label`; колір не єдиний носій).
 * ⚠ Повні `PipelineStepBadge` п'ять разів у рядку таблиці не вміщаються на 1366 px.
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
