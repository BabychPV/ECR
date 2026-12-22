import { describe, expect, it } from 'vitest';
import type { ColumnDto } from '@/api/types';
import { conflictValues, type ConflictColumn } from '../conflictValue';

const source = (dataType: string, rest: Partial<ConflictColumn> = {}): ConflictColumn => ({
  column: { dataType, lookupRegistryDefId: 5 } as ColumnDto,
  ...rest,
});

describe('conflictValues: both values as the cell shows them', () => {
  it('a list entry by its name, not by its number', () => {
    const labelOf = (registryId: number, id: number): string | undefined => (registryId === 5 ? { 1: 'Running', 2: 'Stopped' }[id] : undefined);

    expect(conflictValues(2, '1', source('Lookup', { labelOf }))).toEqual(['Stopped', 'Running']);
  });

  it('two entries of one name are told apart by the number', () => {
    expect(conflictValues(2, 1, source('Lookup', { labelOf: () => 'Pump' }))).toEqual(['Pump (2)', 'Pump (1)']);
  });

  it('a date without the midnight hour of the store', () => {
    const [yours, theirs] = conflictValues('2026-09-15', '2026-09-16T00:00:00', source('Date'));

    expect(theirs).not.toContain('T00');
    expect(yours).not.toBe(theirs);
  });

  it('a number keeps every digit and loses only the zeros of the store', () => {
    expect(conflictValues('0.1000000000000001', '12.4000000000000000', source('Decimal'))).toEqual(['0.1000000000000001', '12.4']);
  });

  it('an empty value is a word', () => {
    expect(conflictValues(null, '', source('String'))).toEqual(['⟦grid.conflictNoValue⟧', '⟦grid.conflictNoValue⟧']);
  });

  it('an unknown column: the value as it is stored', () => {
    expect(conflictValues(22, '11.0000000000000000', undefined)).toEqual(['22', '11']);
  });
});
