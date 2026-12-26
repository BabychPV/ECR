import { readFileSync, readdirSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * C10: a row aligned by its bottom edge puts everything beside a field at the bottom of the hint or error UNDER the field, not at the
 * field. Such a row is a `FieldRow`; what has no label of its own stands in it in `FieldRowActions`.
 */
const Src = path.resolve(process.cwd(), 'src');

/** The error only colours these fields (`true`/`false`, no text under them): nothing can move. */
const ColourOnly: readonly string[] = ['features/registries/SumRuleForm.tsx'];

const BottomAligned = /<(Group|Flex)\b[^>]*?\balign=(?:"(?:flex-)?end"|\{['"](?:flex-)?end['"]\})/g;

/** The element that opens at `start`, up to its closing tag. */
function elementAt(source: string, tag: string, start: number): string {
  let depth = 0;
  for (const match of source.slice(start).matchAll(new RegExp(`<(/?)${tag}\\b(?:=>|[^>])*?(/?)>`, 'g'))) {
    if (match[1] === '/') depth -= 1;
    else if (match[2] !== '/') depth += 1;
    if (depth === 0) return source.slice(start, start + match.index + match[0].length);
  }

  return source.slice(start);
}

/** Lines of bottom-aligned rows with a text under a field. */
function offenders(source: string): number[] {
  return [...source.matchAll(BottomAligned)]
    .filter((match) => /\b(description|error)=/.test(elementAt(source, match[1] ?? 'Group', match.index)))
    .map((match) => source.slice(0, match.index).split('\n').length);
}

describe('C10: a field with a hint and what stands beside it', () => {
  it('no row is aligned by the bottom edge of the hint or error of its field', () => {
    const found = readdirSync(Src, { recursive: true, encoding: 'utf8' })
      .map((file) => file.replaceAll('\\', '/'))
      .filter((file) => file.endsWith('.tsx') && !file.includes('__tests__') && !ColourOnly.includes(file))
      .flatMap((file) => offenders(readFileSync(path.join(Src, file), 'utf8')).map((line) => `${file}:${String(line)}`));

    expect(found, 'use FieldRow / FieldRowActions from @/shared/ui/FieldRow').toEqual([]);
  });

  it('the guard sees the pattern, also behind arrow functions, and leaves a row without a hint alone', () => {
    const row = (field: string): string => `<Group gap="xs" align="end"><TextInput onChange={(e) => f(e)} ${field} /><Button /></Group>`;

    expect(offenders(row('description={hint}'))).toEqual([1]);
    expect(offenders(row('error={wrong}'))).toEqual([1]);
    expect(offenders(row('label={name}'))).toEqual([]);
    expect(offenders(`${row('label={name}')}<TextInput description={hint} />`)).toEqual([]);
  });
});
