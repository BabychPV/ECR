import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * Grid virtualization is not disabled (`ФВ-14.29`).
 *
 * ⚠ The proof itself "500×60 draws only the window" is in the browser
 * (`e2e/virtualGrid.spec.ts`: 300 cells in the DOM out of 30,000; with
 * `disableVirtualX/Y` - 30,000, red). There the STAND with `DocumentGrid` parameters is measured. This
 * guard - in CI on every push - keeps the stand tied to the product: no grid disables virtualization,
 * and the stand does not diverge from
 * `DocumentGrid` in the parameters the number of mounted rows depends on.
 */
const read = (file: string): string => readFileSync(path.resolve(process.cwd(), 'src', file), 'utf8');

const Product = read('features/grid/DocumentGrid.tsx');
const Stand = read('pages/VirtualGridStandPage.tsx');

describe('ФВ-14.29: віртуалізація сітки', () => {
  it.each([
    ['DocumentGrid', Product],
    ['стенд', Stand],
  ])('ФВ-14.4: %s не вимикає віртуалізацію', (_name, code) => {
    expect(code).not.toMatch(/disableVirtual[XY]/);
  });

  it.each(['theme="compact"', 'rowSize={rowSize}', 'style={{ height: GridHeight }}'])(
    'стенд і DocumentGrid мають однаковий %s',
    (prop) => {
      expect(Product).toContain(prop);
      expect(Stand).toContain(prop);
    },
  );
});
