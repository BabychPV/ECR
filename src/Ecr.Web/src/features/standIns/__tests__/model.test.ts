import { describe, expect, it } from 'vitest';
import { dayBefore, documentsText, overlapping } from '@/features/standIns/model';
import { standIn } from './fixture';

const Owner = { projectId: 7, ownerUserId: 1 };
const terms = (firstDay: string, lastDay: string, documentIds: readonly number[] | null = null) => ({ firstDay, lastDay, documentIds });

describe('documents of a stand-in', () => {
  it.each([
    [{}, '⟦standIn.documents.allCount (n=6)⟧'],
    [{ allDocuments: false, documents: [{ id: 42, businessKey: 'NORTH-A' }] }, '⟦standIn.documents.someCount (n=1, total=6)⟧'],
    [{ allDocuments: false, documents: [{ id: 42, businessKey: 'NORTH-A' }], ownerDocumentCount: null }, '⟦standIn.documents.chosenCount (n=1)⟧'],
  ])('says how many they are, and of how many only where the answer has it: %j', (over, text) => {
    expect(documentsText(standIn(over))).toBe(text);
  });
});

describe('days of a stand-in', () => {
  it('goes to the day before over the end of a month and of a year', () => {
    expect(dayBefore('2027-03-01')).toBe('2027-02-28');
    expect(dayBefore('2028-03-01')).toBe('2028-02-29');
    expect(dayBefore('2027-01-01')).toBe('2026-12-31');
  });

  it.each([
    ['2027-02-20', '2027-02-28', false],
    ['2027-02-20', '2027-03-01', true],
    ['2027-03-12', '2027-03-20', true],
    ['2027-03-13', '2027-03-20', false],
  ])('days %s - %s meet the other person: %s', (first, last, meets) => {
    expect(overlapping([standIn()], Owner, terms(first, last), null) !== null).toBe(meets);
  });

  it('compares only entries that are not over, of the same owner and project, and not the entry itself', () => {
    const days = terms('2027-03-05', '2027-03-06');
    expect(overlapping([standIn({ state: 'EndedEarly' })], Owner, days, null)).toBeNull();
    expect(overlapping([standIn({ state: 'Planned' })], Owner, days, null)).not.toBeNull();
    expect(overlapping([standIn({ ownerUserId: 2 })], Owner, days, null)).toBeNull();
    expect(overlapping([standIn({ projectId: 8 })], Owner, days, null)).toBeNull();
    expect(overlapping([standIn()], Owner, days, 5)).toBeNull();
  });

  it('lets two people work on the same days in different documents', () => {
    const one = standIn({ allDocuments: false, documents: [{ id: 42, businessKey: 'NORTH-A' }] });
    const days = ['2027-03-05', '2027-03-06'] as const;
    expect(overlapping([one], Owner, terms(...days, [43]), null)).toBeNull();
    expect(overlapping([one], Owner, terms(...days, [42, 43]), null)).not.toBeNull();
    expect(overlapping([one], Owner, terms(...days), null)).not.toBeNull();
  });
});
