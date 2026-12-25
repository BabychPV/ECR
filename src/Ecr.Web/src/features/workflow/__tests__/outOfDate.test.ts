import { describe, it, expect } from 'vitest';
import { approvalReasonText, outOfDateLines, type OutOfDateFacts } from '../outOfDate';

const At = '2026-01-06T08:00:00Z';
const facts: OutOfDateFacts = {
  hash: 'h', state: 'changed', calculatedAt: At, hiddenSheets: 0,
  changes: [
    { sheetDefId: 1, sheetCode: 'S1', sheetName: { values: { en: 'Flows' } }, periodKey: 202601, changedAt: At, changedBy: 'Person', cause: 'UserEdit' },
    { sheetDefId: 2, sheetCode: 'S2', sheetName: { values: {} }, periodKey: null, changedAt: At, changedBy: null, cause: 'LaterOrigin' },
  ],
  behind: [{ sheetDefId: 3, sheetCode: 'S3', sheetName: { values: { en: 'Fuel' } }, neverCalculated: true }],
  registries: [],
};

describe('fx-approve-outdated: the words for out-of-date numbers', () => {
  it('one line per sheet; a sheet without a name by its code, a cause that is not known yet in general words', () => {
    const lines = outOfDateLines(facts);
    expect(lines).toHaveLength(3);
    expect(lines[0]).toContain('audit.originLabel.UserEdit');
    expect(lines[0]).toContain('Person');
    expect(lines[1]).toContain('workflow.outOfDate.sheetOtherMonth');
    expect(lines[1]).toContain('workflow.outOfDate.cause.other');
    expect(lines[1]).not.toContain('LaterOrigin');
    expect(lines[2]).toContain('Fuel');
    expect(lines[2]).toContain('workflow.outOfDate.cause.neverCalculated');
  });

  it('the history says how many entries did not fit and how many sheets are hidden', () => {
    const text = approvalReasonText(
      `outOfDate=${JSON.stringify({ k: 'changed', c: At, n: 4, h: 2, s: [{ i: 1, s: 'S1', t: { en: 'Flows' }, m: 202601, at: At, by: 'Person', w: 'Integration' }] })}`,
    ).split('\n');
    expect(text).toHaveLength(4);
    expect(text[0]).toContain('workflow.outOfDate.history');
    expect(text[1]).toContain('workflow.outOfDate.cause.source');
    expect(text[2]).toContain('workflow.outOfDate.more');
    expect(text[3]).toContain('workflow.outOfDate.hidden');
  });

  it('a changed registry is a line of its own, also when nothing else changed, and is no change of another month', () => {
    const lines = outOfDateLines({ ...facts, changes: [], behind: [], registries: [{ code: 'FUEL', name: { values: { en: 'Fuels' } }, changedAt: At }] });
    expect(lines).toHaveLength(1);
    expect(lines[0]).toContain('Fuels');
    expect(lines[0]).toContain('workflow.outOfDate.cause.registry');
    const text = approvalReasonText(
      `outOfDate=${JSON.stringify({ k: 'changed', c: At, n: 1, h: 0, s: [{ i: 0, s: 'FUEL', t: { en: 'Fuels' }, at: At, w: 'registry' }] })}`,
    );
    expect(text).toContain('Fuels');
    expect(text).not.toContain('sheetOtherMonth');
  });

  it('a change whose person and time are kept back says so, in the dialog and in the history', () => {
    const [own, other] = outOfDateLines({
      ...facts, behind: [], changes: facts.changes.map((change) => ({ ...change, changedAt: null, changedBy: null })),
    });
    expect(own).toContain('Flows');
    expect(own).toContain('workflow.outOfDate.partly');
    expect(other).toContain('workflow.outOfDate.sheetOtherMonth');
    expect(outOfDateLines(facts).join()).not.toContain('workflow.outOfDate.partly');

    const text = approvalReasonText(
      `outOfDate=${JSON.stringify({ k: 'changed', c: At, n: 3, h: 0, s: [
        { i: 1, s: 'S1', t: { en: 'Flows' }, m: 202601, w: 'UserEdit' }, { i: 2, s: 'S2', w: 'UserEdit' }, { i: 3, s: 'S3', w: 'notCalculatedAgain' },
      ] })}`,
    ).split('\n');
    expect(text[1]).toContain('workflow.outOfDate.partly');
    expect(text[2]).toContain('workflow.outOfDate.sheetOtherMonth');
    expect(text[3]).not.toContain('workflow.outOfDate.partly');
    expect(text[3]).not.toContain('sheetOtherMonth');
  });

  it('the comment of a person is shown as it is', () => {
    for (const reason of ['numbers of unit 4 are wrong', 'outOfDate=soon', 'outOfDate={', 'outOfDate={}']) expect(approvalReasonText(reason)).toBe(reason);
    expect(approvalReasonText(null)).toBe('');
  });
});
