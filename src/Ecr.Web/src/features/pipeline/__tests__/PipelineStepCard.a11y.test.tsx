import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { PipelineStepCard } from '@/features/pipeline/PipelineStepCard';
import type { PipelineStepState } from '@/features/pipeline/pipelineSteps';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Shell, Themes } from '@/test/__tests__/a11yFixtures';

/**
 * Pipeline steps (`ФВ-14.3`, area 9) — axe without blocking violations in both
 * themes (`ФВ-14.16`), including the highlighted "narrows to zero" step and the badge
 * of each state.
 *
 * ⚠ The cards are checked separately from the page: the `/admin/pipeline` route in the
 * a11y suite is scanned without a selected entity, i.e. without steps, and the content of
 * the steps (schedule, mappings) already has its own a11y tests.
 */
const States: readonly PipelineStepState[] = ['ok', 'zero', 'idle', 'warn', 'off', 'error'];

afterEach(cleanup);

describe('Кроки конвеєра — axe без блокуючих порушень', () => {
  it.each(Themes)('тема %s: усі стани, один крок підсвічено', async (scheme) => {
    const { container } = render(
      <Shell colorScheme={scheme}>
        {States.map((state, index) => (
          <PipelineStepCard
            key={state}
            step={{ key: 'map', state, points: state === 'zero' ? 0 : 12 }}
            index={index + 1}
            title={`Step ${state}`}
            hint="What the step does."
            zeroHint="Collected rows fall under no active mapping."
          />
        ))}
      </Shell>,
    );

    // The highlight is really on screen — otherwise a green axe would prove nothing.
    expect(container.querySelectorAll('[data-narrowed="true"]')).toHaveLength(1);

    const violations = await findViolations(container);

    expect(violations, describeViolations(violations)).toHaveLength(0);
  });
});
