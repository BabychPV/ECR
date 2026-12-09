import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

// ✎ fx-version-diff-wide: діалоги порівняння версій — майже на весь екран, таблиця без горизонтальної прокрутки.
const read = (rel: string): string => readFileSync(path.resolve(__dirname, rel), 'utf8');

describe('діалоги порівняння версій — широкий екран', () => {
  it.each(['../VersionDiff.tsx', '../../methodologies/VersionDiffModal.tsx'])('%s: ширина 95vw, не xl', (file) => {
    const source = read(file);
    expect(source).toContain('size="min(95vw, 1800px)"');
    expect(source).not.toContain('size="xl"');
    expect(source).toContain('ecr-version-diff-scroll');
  });

  it('css: прокрутка лише тіла, фіксована розкладка, перенос тексту, бейдж без обрізання', () => {
    const css = read('../versionDiff.css');
    expect(css).toMatch(/max-height:\s*calc\(100dvh/);
    expect(css).toContain('table-layout: fixed');
    expect(css).toContain('overflow-wrap: anywhere');
    expect(css).toMatch(/Badge-label\s*\{[^}]*text-overflow: clip/s);
  });
});
