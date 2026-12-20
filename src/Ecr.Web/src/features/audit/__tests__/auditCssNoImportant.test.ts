import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * P3 of Audit-2 (ui-sheet-focus): CSS of the audit journal, the document action panel and the hamburger — without `!important`,
 * the audit journal wraps whole words (`break-word`), not `anywhere` (which cut «administ/rator»).
 */
const Root = resolve(process.cwd(), 'src');
const read = (path: string): string => readFileSync(resolve(Root, path), 'utf8');

/** Without comments: the word `!important` is allowed in explanations. */
const code = (path: string): string => read(path).replace(/\/\*[\s\S]*?\*\//g, '');

describe('CSS без !important', () => {
  it.each(['features/audit/auditTable.css', 'features/documents/documentToolbar.css', 'app/narrowShell.css'])(
    '%s',
    (path) => {
      expect(code(path)).not.toContain('!important');
    },
  );
});

describe('журнал аудиту: перенос слів', () => {
  // ✎ P-1124-4: the second `anywhere` — only technical identifiers (`[data-audit-technical]`: correlation GUID, task),
  // not words: breaking inside them cuts nothing, and without it the GUID stretched the table.
  it('break-word + word-break: normal; `anywhere` лише для «Було → стало» і технічних ідентифікаторів', () => {
    const css = code('features/audit/auditTable.css');

    expect(css).toContain('overflow-wrap: break-word');
    expect(css).toContain('word-break: normal');
    expect(css.match(/anywhere/g)?.length).toBe(2);
    expect(css).toMatch(/:has\(\[data-audit-was-becomes\]\)\s*\{[^}]*anywhere/);
    expect(css).toMatch(/\[data-audit-technical\]\s*\{[^}]*anywhere/);
  });

  // ✎ P-1124-4 (live screen 24.11: the «Changed at» heading — two lines, the date — three): on the desktop the headings and
  // time are on one line; on a phone — not (page scroll, C1 P3-1). Mutation: remove `nowrap` — red.
  it('заголовки й час запису — nowrap від 64em, не на телефоні', () => {
    const css = code('features/audit/auditTable.css');

    expect(css).toMatch(
      /@media \(min-width: 64em\)\s*\{\s*\.ecr-audit-table th,\s*\.ecr-audit-table td\[data-audit-time-cell\]\s*\{\s*white-space: nowrap;/,
    );
    expect(css.replace(/@media[^{]*\{[\s\S]*?\}\s*\}/g, '')).not.toContain('nowrap');
  });
});
