import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { TextScale } from '../textSize';

describe('TextScale (F412)', () => {
  it.each(['large', 'xlarge'] as const)('%s is the scale of tokens.css', (size) => {
    const css = readFileSync(resolve(process.cwd(), 'src/shared/theme/tokens.css'), 'utf8');
    const rule = new RegExp(`data-ecr-text-size=['"]${size}['"]\\][^}]*--mantine-scale:\\s*([\\d.]+)`).exec(css);
    expect(Number(rule?.[1])).toBe(TextScale[size]);
  });
});
