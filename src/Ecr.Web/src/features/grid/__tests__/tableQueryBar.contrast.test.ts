import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * AC-0 (copy of live, 22.12): the «no longer matches» text was `--mantine-color-yellow-text`, 1.86:1 on white.
 * Text in the query bar takes its warning colour from `--ecr-warning`, which `theme/__tests__/contrast.test.ts` holds
 * at 4.5:1 or more on every page surface in the light and the dark theme.
 */
const css = readFileSync(path.resolve(process.cwd(), 'src', 'features', 'grid', 'tableQueryBar.css'), 'utf8');

describe('query bar text colour', () => {
  it('the stale text uses the contrast-gated status colour', () => {
    expect(/\.ecr-tq-stale\s*\{[^}]*\bcolor:\s*var\(--ecr-warning\)/.test(css)).toBe(true);
  });

  it('no text colour outside the theme gate', () => {
    expect(css).not.toMatch(/[\s;{]color:\s*var\(--mantine-color-(?!dimmed)[a-z]+-text\)/);
  });
});
