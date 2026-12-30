import { readFileSync, readdirSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * The plan that divides the browser tests between runners (`tools/e2e-stand.ps1`). A spec that no shard claims runs in shard 1, so nothing new is left
 * out; what the plan does name has to exist and to be named once: a spec claimed twice runs twice, and a dead name says that a test runs where none does.
 */
const folder = resolve(process.cwd(), 'e2e');
const plan = JSON.parse(readFileSync(resolve(folder, 'shard-plan.json'), 'utf8')) as {
  readonly nightly: string[];
  readonly pinnedToShard1: string[];
  readonly claims: Record<string, string[]>;
};
const specs = new Set(readdirSync(folder, { recursive: true, encoding: 'utf8' }).map((path) => path.replace(/^.*[\\/]/u, '')));
const named = [...plan.nightly, ...plan.pinnedToShard1, ...Object.values(plan.claims).flat()];
/** `file::title` claims a part of a file. */
const fileOf = (entry: string): string => entry.split('::')[0] ?? entry;

describe('the shard plan of the browser tests', () => {
  it('names no spec that does not exist', () => {
    expect(named.length).toBeGreaterThan(100);
    expect(named.filter((entry) => !specs.has(fileOf(entry)))).toEqual([]);
  });

  it('names every spec once', () => {
    const whole = new Set(named.filter((entry) => !entry.includes('::')));
    const twice = named.filter((entry, at) => named.indexOf(entry) !== at || (entry.includes('::') && whole.has(fileOf(entry))));
    expect(twice).toEqual([]);
  });
});
