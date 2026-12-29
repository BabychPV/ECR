import { render } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { useHeadFit } from '../useHeadFit';

function Row() {
  const ref = useHeadFit();

  return (
    <div>
      <div ref={ref} data-testid="left">
        <div className="ecr-doc-status">
          <span className="ecr-head-month">January 2026</span>
        </div>
      </div>
      <div />
    </div>
  );
}

afterEach(() => {
  vi.restoreAllMocks();
});

it('goes on giving up parts while the month is cut, although the row itself does not overflow', () => {
  // jsdom has no layout: the month has 40 px up to level 4 and its 83 px from level 5 on.
  vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockImplementation(function (this: HTMLElement) {
    return this.className === 'ecr-head-month' && Number(this.closest<HTMLElement>('[data-fit]')?.dataset['fit']) < 5 ? 40 : 83;
  });
  vi.spyOn(Element.prototype, 'scrollWidth', 'get').mockReturnValue(83);
  const { getByTestId } = render(<Row />);

  expect(getByTestId('left').dataset['fit']).toBe('5');
});
