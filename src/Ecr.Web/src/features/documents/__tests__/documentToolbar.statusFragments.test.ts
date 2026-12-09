import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

// ✎ ux-typing-1366: на 1366 px стан документа ~810 px; прогрес і перелік місяців ховаються до 900 px, а не показуються уламками.
describe('documentToolbar.css: рядок статусу на 1366 px', () => {
  const css = readFileSync(path.resolve(__dirname, '../documentToolbar.css'), 'utf8');

  it('прогрес і місяці ховаються, коли стану тісно (< 900 px), а не лише < 800', () => {
    // ✎ doc-header-redesign: рядка `year-months-status` більше немає (стани місяців — смужка шапки).
    expect(css).toMatch(/@container doc-status \(max-width: 900px\)\s*\{[^}]*document-progress[^}]*display: none/s);
    expect(css).not.toContain('@container doc-status (max-width: 800px)');
  });
});
