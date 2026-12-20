import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * Ratchet of raw failure texts on the client (`ФВ-14.9a`, `Q-341`).
 *
 * ⛔ Subject. `EcrApiError.message` is `detail ?? title` WITHOUT language handling:
 * for a failure without `messageKey` it is a developer's sentence in Ukrainian — a language that
 * the product does not have (`D-95`: en, ru, kz). Only what passed may be shown
 * `problemText` (`ErrorAlert`, `showApiError`, `problemText(…).detail`).
 * The server half of the debt is guarded by `MessageKeyRatchetTests` (Architecture);
 * this one is client-side: places where a screen takes the failure text AROUND the handling.
 *
 * ⚠ Why a list of files with a number, not a ban. Some occurrences are legitimate:
 * a technical detail under a disclosure (`RenderErrorScreen`), the handling itself
 * (`problemText`), a CHECK message that the server already returned in the
 * user's language. A ban would make them all red; the list fixes the measurement and
 * does not let it grow. The check goes BOTH WAYS, like the server guard:
 * a number that became smaller is also red — the debt narrows only by an entry.
 *
 * ⚠ The sieve is textual and coarse deliberately: it counts `<something>error.message`,
 * `<something>Error.message` and `String(<something>error)` in code without comments. It
 * does not see destructuring (`const { message } = error`) — this is the measurement's limit,
 * named here, not hidden.
 */

/** Measurement: file (from `src/`) → how many occurrences are allowed. */
const Ledger: Readonly<Record<string, number>> = {
  // A technical detail under a disclosure — not for reading, for reporting.
  'app/RenderErrorScreen.tsx': 1,
  // The handling itself: `suppressed` goes to diagnostics, not to the screen.
  'shared/ui/problemText.ts': 1,
};

const Root = path.resolve(process.cwd(), 'src');

const Site = /\b\w*[eE]rror\??\.message\b|String\(\s*(?:[\w.?]+\.)?\w*[eE]rror\s*\)/g;

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);

    if (statSync(full).isDirectory()) return name === '__tests__' ? [] : sources(full);

    return /\.(ts|tsx)$/.test(name) && !/\.(test|spec)\.tsx?$/.test(name) && !name.endsWith('.d.ts') ? [full] : [];
  });
}

/** Code without comments: a mention of the defect in an explanation is not a defect. */
function codeOf(file: string): string {
  return readFileSync(file, 'utf8')
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .replace(/(^|[^:'"`\\])\/\/.*$/gm, '$1');
}

function measure(): Map<string, number> {
  const found = new Map<string, number>();

  for (const file of sources(Root)) {
    const count = codeOf(file).match(Site)?.length ?? 0;

    if (count > 0) found.set(path.relative(Root, file).split(path.sep).join('/'), count);
  }

  return found;
}

describe('ФВ-14.9a: сирий текст відмови повз problemText не стає частішим', () => {
  it('замір збігається з переліком в обидва боки', () => {
    const actual = measure();
    const failures: string[] = [];

    for (const [file, count] of [...actual].sort()) {
      const allowed = Ledger[file] ?? 0;

      if (count > allowed) {
        failures.push(
          `${file}: сирих текстів відмови ${count}, дозволено ${allowed}. ` +
            'Покажи `problemText(error).detail ?? problemText(error).title`, `refusalText(error)` (grid) або `<ErrorAlert error={…} />`.',
        );
      } else if (count < allowed) {
        failures.push(`${file}: лишилось ${count}, а перелік обіцяє ${allowed} — зменш число в Ledger.`);
      }
    }

    for (const [file, allowed] of Object.entries(Ledger)) {
      if (!actual.has(file)) failures.push(`${file}: у переліку ${allowed}, а входжень немає — прибери рядок.`);
    }

    expect(failures.join('\n')).toBe('');
  });

  it('сито бачить усі три форми й не бачить коментар', () => {
    const sample = [
      '<Text>{remove.error?.message}</Text>',
      'setSaveError(error.message);',
      'setSaveError(String(error));',
      'show(String(usage.error));',
      '// error.message у поясненні',
      'const text = problemText(error).detail;',
    ].join('\n');

    expect(sample.replace(/(^|[^:'"`\\])\/\/.*$/gm, '$1').match(Site)).toHaveLength(4);
  });
});
