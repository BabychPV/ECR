import { describe, expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import path from 'node:path';

// ✎ ux-typing-1366: пункти «More» з двома блоками тексту мають назву лише із заголовка, підказка - опис.
describe('DocumentActionBar: назви пунктів перерахунку', () => {
  const source = readFileSync(path.resolve(__dirname, '../DocumentActionBar.tsx'), 'utf8');

  it.each(['recalculate', 'document-recalculate-full', 'document-recalculate-whole'])('%s: labelledby + describedby', (key) => {
    expect(source).toContain(`aria-labelledby="menu-${key}-title"`);
    expect(source).toContain(`id="menu-${key}-title"`);
    expect(source).toContain(`aria-describedby="menu-${key}-hint"`);
    expect(source).toContain(`id="menu-${key}-hint"`);
  });
});
