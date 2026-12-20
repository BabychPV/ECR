import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, it, expect } from 'vitest';

/**
 * `X-08`: raw `error.message` on screen.
 *
 * ⛔ `EcrApiError.message` is `detail ?? title` WITHOUT language parsing: the raw
 * server sentence (in Ukrainian, without `messageKey`), and for a non-our failure
 * `String(error)` — `TypeError: Failed to fetch`. Only what
 * `problemText` let through may be shown (`showApiError`, `ErrorAlert`).
 *
 * ⚠ The file list is those where the defect was found live (UX pass, fourth
 * round). A text guard, not a render, because the failure here is in five different
 * dialogs and toasts, and each separate render test would check one path out of
 * five. The behaviour of the parsing itself is guarded by `problemText.test.ts` and
 * `transportTitle.test.ts`; the render proof — `RoleActions.test.tsx`,
 * `UserAccessEditor.partialSave.test.tsx`.
 */

const Files = [
  'features/mapping/CreateMappingModal.tsx',
  'pages/admin/GrantsPanel.tsx',
  'pages/admin/SourcesPage.tsx',
  'features/security/RoleActions.tsx',
  'features/security/UserAccessEditor.tsx',
];

/** Code without comments: a mention of the defect in an explanation is not a defect. */
function codeOf(file: string): string {
  const text = readFileSync(path.resolve(process.cwd(), 'src', file), 'utf8');

  return text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:'"`])\/\/.*$/gm, '$1');
}

describe('X-08: сирий текст відмови не йде на екран', () => {
  it.each(Files)('%s не показує error.message / String(error)', (file) => {
    const code = codeOf(file);

    // ⛔ The mutation «restore `error instanceof EcrApiError ? error.message :
    // String(error)`» in any of the files turns its row red.
    expect(code).not.toMatch(/\berror\.message\b/);
    expect(code).not.toMatch(/String\(error\)/);
  });
});
