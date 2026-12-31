import { describe, expect, it } from 'vitest';
import { cellAuthorName } from '@/features/audit/authorOptions';

describe('F384: author of a cell change made in place of the owner', () => {
  const row = { changedByUserId: 7, changedByDisplayName: 'Ann', inPlaceOfDisplayName: 'Boris' };

  it('names the person and the owner', () => {
    const shown = cellAuthorName({ ...row, origin: 'UserEdit' });
    expect(shown).toContain('standIn.history');
    expect(shown).toContain('Ann');
    expect(shown).toContain('Boris');
  });

  it('a change of the system names nobody else', () => {
    expect(cellAuthorName({ ...row, origin: 'Recalculation' })).toContain('audit.systemAuthor');
  });
});
