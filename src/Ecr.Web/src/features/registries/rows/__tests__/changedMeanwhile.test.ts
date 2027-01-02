import { describe, expect, it } from 'vitest';
import { changedRowKeys, keepTyped } from '../changedMeanwhile';

describe('changedMeanwhile', () => {
  it('takes only the rows refused as changed by somebody else', () => {
    const problems = new Map([
      ['e:1', [{ messageKey: 'err.ECR-REG-4093.entryChanged' }]],
      ['e:2', [{ messageKey: 'err.ECR-REG-0422.requiredField' }]],
    ]);
    expect(changedRowKeys(problems)).toEqual(['e:1']);
  });

  it('keeps the typed values, names the fields both have changed, drops a value that is stored already', () => {
    expect(keepTyped({ A: '1', B: '2', C: '3', D: null }, { A: '9', B: '8', C: '7', D: '5' }, { A: '1', B: '4', C: '7', D: '6' })).toEqual({
      values: { A: '9', B: '8', D: '5' },
      both: ['B', 'D'],
    });
  });

  it('names the field when the value at the opening is not known, and treats a cleared value as empty', () => {
    expect(keepTyped(undefined, { A: '9' }, { A: '1' }).both).toEqual(['A']);
    expect(keepTyped<string | null>({ A: '1' }, { A: null }, { A: null })).toEqual({ values: {}, both: [] });
  });
});
