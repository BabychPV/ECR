import { readFileSync } from 'node:fs';
import path from 'node:path';
import { createRef } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import { UiStringsTable } from '../UiStringsTable';

/**
 * CL-19 (B-4): at 500 px width the catalogue table must not push the page wider.
 *
 * ⚠ jsdom does not apply external styles and does not measure layout, so the proof is two-part: the table
 * carries a class, and the stylesheet contains a wrap rule for that class (like `stickyTableContext.test.ts`).
 * The measurement itself (`scrollWidth <= innerWidth` at 500) — an a11y/visual run in CI.
 */
const css = readFileSync(
  path.resolve(process.cwd(), 'src/features/localization/uiStringsTable.css'),
  'utf8',
).replace(/\/\*[\s\S]*?\*\//g, '');

describe('UiStringsTable: перенос довгих ключів', () => {
  it('таблиця має клас, а правило дозволяє перенос усередині слова', () => {
    renderWithQuery(
      <UiStringsTable
        visible={['grid.cellColor.scope.selection']}
        hasMore={false}
        sentinel={createRef<HTMLDivElement>()}
        strings={{ 'grid.cellColor.scope.selection': 'Selection' }}
        original={{ 'grid.cellColor.scope.selection': 'Selection' }}
        isDefault
        lang="en"
        customized={new Set()}
        editingKey={null}
        draft=""
        saving={false}
        onDraftChange={vi.fn()}
        onEdit={vi.fn()}
        onCancel={vi.fn()}
        onSave={vi.fn()}
        onRevert={vi.fn()}
      />,
    );

    const table = screen.getByRole('table');

    expect(table.classList.contains('ecr-ui-strings-table')).toBe(true);
    // The header stays sticky: the shared class remains alongside, there is no scrolling wrapper.
    expect(table.classList.contains('ecr-sticky-head')).toBe(true);
    expect(css).toMatch(/\.ecr-ui-strings-table td[^{]*\{[^}]*overflow-wrap:\s*anywhere/);
    expect(css).not.toMatch(/overflow-x\s*:\s*(auto|scroll)/);
  });
});
