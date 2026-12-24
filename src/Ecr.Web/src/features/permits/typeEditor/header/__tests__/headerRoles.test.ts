import { describe, expect, it } from 'vitest';
import { canPublishHeader, fieldOptions, holderOf, mismatchedRoles, missingRoles, movedRoles, withRole } from '../headerRoles';
import { field, manyFields, nineFields, Published, Roles } from './headerFixtures';

describe('headerRoles', () => {
  it('one field holds one role: giving a role takes it from the old holder', () => {
    const next = withRole(nineFields(), 'r.beta', 'Extended');
    expect(holderOf(next, 'r.beta')?.code).toBe('Extended');
    expect(next.find((c) => c.code === 'Closed')?.systemRole).toBeNull();
    expect(next.filter((c) => c.systemRole === 'r.beta')).toHaveLength(1);
  });

  it('only the changed columns are new objects', () => {
    const before = nineFields();
    const after = withRole(before, 'r.beta', 'Extended');
    expect(after.filter((c, i) => c !== before[i]).map((c) => c.code)).toEqual(['Closed', 'Extended']);
  });

  it('a selector offers fields of the right type, and says which are left out and why', () => {
    const options = fieldOptions(nineFields(), Roles, Roles[1]!);
    expect(options.offered.map((c) => c.code)).toEqual(['Closed', 'Extended']);
    expect(options.heldByOther.map((h) => [h.column.code, h.role.code])).toEqual([['Issued', 'r.gamma']]);
    expect(options.wrongType).toHaveLength(6);
  });

  it('finds moved, missing and mismatched roles; publishing is stopped by missing and mismatched only', () => {
    const moved = withRole(nineFields(), 'r.beta', 'Extended');
    expect(movedRoles(moved, Roles, Published).map((r) => r.code)).toEqual(['r.beta']);
    expect(canPublishHeader(moved, Roles)).toBe(true);
    const empty = withRole(nineFields(), 'r.alpha', null);
    expect(missingRoles(empty, Roles).map((r) => r.code)).toEqual(['r.alpha']);
    expect(canPublishHeader(empty, Roles)).toBe(false);
    const wrong = nineFields().map((c) => (c.code === 'Place' ? { ...c, dataType: 'Int' } : c));
    expect(mismatchedRoles(wrong, Roles).map((r) => r.code)).toEqual(['r.delta']);
    expect(canPublishHeader(wrong, Roles)).toBe(false);
  });

  it('without a published version nothing counts as moved', () => {
    expect(movedRoles(withRole(nineFields(), 'r.beta', 'Extended'), Roles, undefined)).toEqual([]);
  });

  it('works for one field, sixty fields and a different set of roles', () => {
    expect(missingRoles([field('Only', 'Only', 'String')], Roles).map((r) => r.code)).toEqual(['r.alpha', 'r.beta']);
    const sixty = manyFields(60);
    expect(fieldOptions(sixty, Roles, Roles[0]!).offered).toHaveLength(15);
    const other = [{ code: 'x', nameKey: 'k', dataType: 'Int', required: true }];
    expect(fieldOptions(sixty, other, other[0]!).offered).toHaveLength(15);
    expect(canPublishHeader(withRole(sixty, 'x', 'F_4'), other)).toBe(true);
  });
});
