import { describe, expect, it } from 'vitest';
import { EcrApiError } from '@/api/client';
import { isChangedMeanwhile, mergeTyped } from '../changedMeanwhile';

describe('mergeTyped (F418)', () => {
  it('a typed value stays, an untouched one follows what is stored, and only a field changed by both is named', () => {
    const { values, both } = mergeTyped(
      { a: '1', b: '1', c: '1', d: '1', gone: '1' },
      { a: '2', b: '1', c: '2', d: '2', gone: '1', added: '5' },
      { a: '1', b: '3', c: '3', d: '2' },
    );

    expect(values).toEqual({ a: '2', b: '3', c: '2', d: '2', gone: '', added: '5' });
    expect(both).toEqual(['c']);
  });
});

describe('isChangedMeanwhile (F418)', () => {
  const error = (status: number, errorCode: string): EcrApiError => new EcrApiError({ title: 'x', status, errorCode, correlationId: 'c' });

  it('only the refusal of a changed record counts', () => {
    expect(isChangedMeanwhile(error(409, 'ECR-REG-4093'))).toBe(true);
    expect(isChangedMeanwhile(error(409, 'ECR-REG-0409'))).toBe(false);
    expect(isChangedMeanwhile(new Error('x'))).toBe(false);
  });
});
