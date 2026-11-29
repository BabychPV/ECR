import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * Сторож розміру тексту A / A+ / A++: жодного «голого» px у font-size / line-height / font
 * у `src/**.css` — інакше текст не росте для людини зі слабким зором.
 * Дозволено: `calc(Npx * var(--ecr-fs, 1))` і запасне значення всередині `var(--x, 13px)`.
 */
// ⚠ Через fs, а не `import.meta.glob(?raw)`: vitest віддає порожній рядок замість CSS (css: false) —
// сторож був би сліпим (мутація «голий px» його не червонила).
const srcRoot = join(process.cwd(), 'src');

function listCss(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) return entry.name === 'node_modules' ? [] : listCss(path);
    return entry.name.endsWith('.css') ? [path] : [];
  });
}

const files: Record<string, string> = Object.fromEntries(
  listCss(srcRoot).map((path) => [path, readFileSync(path, 'utf8')]),
);
/** Виняток з обґрунтуванням: висота рядка від висоти елемента керування (вона сама масштабується токеном). */
const Allowed = [/line-height:\s*calc\(var\(--ecr-ctl-height\)\s*-\s*4px\)/];

function offenders(css: string): string[] {
  const text = css.replace(/\/\*[\s\S]*?\*\//g, '');
  const found: string[] = [];

  for (const match of text.matchAll(/(?:^|[;{\s])(font-size|line-height|font)\s*:\s*([^;}]*)/g)) {
    const whole = `${match[1] ?? ''}: ${match[2] ?? ''}`;
    if (Allowed.some((rule) => rule.test(whole))) continue;

    const stripped = (match[2] ?? '')
      .replace(/calc\(\s*[\d.]+px\s*\*\s*var\(--ecr-fs,\s*1\)\s*\)/g, '')
      .replace(/var\([^()]*\)/g, '');

    if (/\d(?:\.\d+)?px\b/.test(stripped)) found.push(whole.trim());
  }

  return found;
}

describe('CSS: розмір шрифту масштабується (AC-1)', () => {
  it('знайшло CSS-файли', () => {
    expect(Object.keys(files).length).toBeGreaterThan(10);
  });

  it('жодного голого px у font-size / line-height / font', () => {
    const bad = Object.entries(files).flatMap(([path, css]) => offenders(css).map((d) => `${path}: ${d}`));
    expect(bad).toEqual([]);
  });

  it('сторож ловить голий px', () => {
    expect(offenders('.a { font-size: 12px; }')).toHaveLength(1);
    expect(offenders('.a { font: 400 12px/1 mono; }')).toHaveLength(1);
    expect(offenders('.a { font-size: calc(12px * var(--ecr-fs, 1)); }')).toHaveLength(0);
    expect(offenders('.a { font-size: var(--mantine-font-size-sm, 13px); }')).toHaveLength(0);
  });
});
