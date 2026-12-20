import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { editsDeferToServer, isEditable } from '@/features/workflow/SheetActions';
import { rowsLockedBySheet, sheetLockClass } from '../cellState';

/*
 * ✎ D-442 (BRIEF-1021 P.3): a submitted sheet is edited only by the approver of the current step; hatching is removed
 * for an approved sheet (and on a submitted one for the approver — there the cells are editable), while "read-only"
 * stays visible as the second carrier (`D-128`, lock in the corner).
 *
 * ⛔ Mutations: `sheetLockClass` for `Submitted` — "submitted keeps hatching for the rest" turns red;
 * `editsDeferToServer('Approved') === true` — "approved locks the grid" turns red; the rule
 * `.ecr-sheet-locked` removes `::after` (the lock) — "the lock stays" turns red.
 */

const css = readFileSync(path.resolve(process.cwd(), 'src/shared/theme/cell-states.css'), 'utf8');

/** Body of the FIRST rule with exactly this selector (up to `}`). */
function ruleBody(selector: string): string {
  const start = css.indexOf(`${selector} {`);
  expect(start, `правило «${selector}» є в cell-states.css`).toBeGreaterThanOrEqual(0);
  const rule = css.slice(start);
  return rule.slice(0, rule.indexOf('}'));
}

describe('D-442: поданий аркуш — правку вирішує сервер по комірці', () => {
  it('поданий аркуш сітку цілком не замикає, затверджений і чернетка — як доти', () => {
    expect(editsDeferToServer('Submitted')).toBe(true);
    expect(editsDeferToServer('Approved')).toBe(false);
    expect(editsDeferToServer('Draft')).toBe(false);

    // Data-changing actions on a submitted one stay closed (the page's `readOnly`). */
    expect(isEditable('Submitted')).toBe(false);
  });

  it('склад рядків поданого й затвердженого аркуша закритий — погоджувач править лише значення', () => {
    expect(rowsLockedBySheet('Submitted')).toBe(true);
    expect(rowsLockedBySheet('Approved')).toBe(true);
    expect(rowsLockedBySheet('Draft')).toBe(false);
    expect(rowsLockedBySheet('Rejected')).toBe(false);
    expect(rowsLockedBySheet(undefined)).toBe(false);
  });
});

describe('D-442: затверджений аркуш — без штриховки, замок лишається (D-128)', () => {
  it('аркушевий клас — лише для затвердженого', () => {
    expect(sheetLockClass('Approved')).toBe('ecr-sheet-locked');

    // ⚠ Submitted: the approver's cells are editable (no hatching anyway), the rest keep the hatching.
    expect(sheetLockClass('Submitted')).toBeUndefined();
    expect(sheetLockClass('Draft')).toBeUndefined();
    expect(sheetLockClass(undefined)).toBeUndefined();
  });

  it('CSS знімає лише штриховку, а не замок і не курсор', () => {
    // ✎ UAT 08.11: there is no hatching in any "read-only" state — neither on an approved sheet nor elsewhere.
    expect(ruleBody('.ecr-cell--read-only')).not.toContain('repeating-linear-gradient');
    expect(css).not.toMatch(/\.ecr-sheet-locked \.ecr-cell--read-only::after/);

    // The second state carrier — shape: the lock in the corner and the cursor of the state itself.
    expect(ruleBody('.ecr-cell--read-only::after')).toContain('mask');
    expect(ruleBody('.ecr-cell--read-only')).toContain('cursor: not-allowed');
  });
});
