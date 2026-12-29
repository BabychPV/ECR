import { describe, expect, it } from 'vitest';
import { totalIsTight } from '../columnWidths';

/** F291: a total of twenty million read "20,66…". Only the whole part counts: a fraction may end with an ellipsis. */
describe('totalIsTight', () => {
  it.each([
    ['20,662,806', 75, true],
    ['20\u00a0662\u00a0806', 75, true],
    ['20,662,806', 140, false],
    ['8,417.7910808503562118', 110, false],
    ['8\u00a0417,7910808503562118', 110, false],
    ['-12,345.5', 75, true],
    ['12', 40, false],
    ['', 30, false],
  ])('%s in %i px: %s', (shown, width, tight) => {
    expect(totalIsTight(shown, width)).toBe(tight);
  });
});
