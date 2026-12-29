import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';
import { CountBadge } from '../CountBadge';

/** F358: the widths themselves are measured in the browser (`e2e/badgesFit.spec.ts`). */
afterEach(cleanup);

describe('CountBadge', () => {
  it.each([
    [7, true],
    [15, false],
    [150, false],
    ['50+', false],
  ])('%s: a circle only for one character, and the whole text', (count, circle) => {
    render(
      <MantineProvider theme={testTheme}>
        <CountBadge count={count} size="sm" aria-label="waiting" data-extra="x" />
      </MantineProvider>,
    );
    const badge = document.querySelector<HTMLElement>('[data-count-badge]');
    expect(badge?.textContent).toBe(String(count));
    expect(badge?.hasAttribute('data-circle')).toBe(circle);
    expect(badge?.style.minWidth).toBe(circle ? '' : 'max-content');
    expect([badge?.getAttribute('aria-label'), badge?.getAttribute('data-extra')]).toEqual(['waiting', 'x']);
  });
});
