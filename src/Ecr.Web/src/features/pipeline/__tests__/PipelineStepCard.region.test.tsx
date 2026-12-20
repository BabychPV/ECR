import { describe, expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import { PipelineStepCard } from '@/features/pipeline/PipelineStepCard';
import { renderWithMantine } from '@/test/render';

/**
 * A pipeline step is a named region (WCAG 1.3.1, 2.4.1): a reader offers the steps in the region list by name.
 *
 * ⛔ Mutation proof (checked by hand 2026-09-30): remove `aria-labelledby` from `<section>` → red
 * (an unnamed `section` has no `region` role).
 */
describe('PipelineStepCard: область з іменем', () => {
  it('кожен крок — region з іменем свого заголовка', () => {
    renderWithMantine(
      <>
        <PipelineStepCard step={{ key: 'collect', state: 'ok', points: 3 }} index={3} title="Collect" hint="h" />
        <PipelineStepCard step={{ key: 'map', state: 'zero', points: 0 }} index={4} title="Map" hint="h" />
      </>,
    );

    expect(screen.getByRole('region', { name: '3. Collect' })).toBeDefined();
    expect(screen.getByRole('region', { name: '4. Map' })).toBeDefined();
  });
});
