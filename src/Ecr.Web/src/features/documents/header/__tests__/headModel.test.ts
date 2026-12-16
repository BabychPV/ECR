import { describe, expect, it } from 'vitest';
import { afterApproveOf, dueOf, nextWaitingOf, roleLineOf, stripGlyphOf, type HeadPeriod } from '../headModel';
import type { HeadActions } from '../monthStatus';

/**
 * ✎ doc-head-a2 (макет A″, людина 16.12): чисті правила шапки — термін (вада 6), роль (вада 7), потік погоджувача (вада 4),
 * знак смуги (вада 1). Дії (що дозволено) вирішує `useSheetActions`; тут лише ЩО показати.
 */
const none: HeadActions = { submit: false, decide: false, reopen: false };
const may = (patch: Partial<HeadActions>): HeadActions => ({ ...none, ...patch });

const dec: HeadPeriod = { periodKey: 202612, state: 'Open', graceEndsAt: '2027-01-21T00:00:00+05:00', endsAt: '2027-02-01T00:00:00+05:00' };

describe('dueOf — «Due …» поруч зі станом (вада 6)', () => {
  it('останній день — доба перед виключною межею graceEndsAt, у поясі майданчика', () => {
    expect(dueOf(dec, 'Draft', new Date(2027, 0, 1))).toEqual({ day: '2027-01-20', daysLeft: 19, urgent: false });
  });

  it('≤ 2 дні або прострочено — терміново', () => {
    expect(dueOf(dec, 'Draft', new Date(2027, 0, 18))?.urgent).toBe(true);
    expect(dueOf(dec, 'Rejected', new Date(2027, 0, 25))).toMatchObject({ daysLeft: -5, urgent: true });
    expect(dueOf(dec, 'Draft', new Date(2027, 0, 17))?.urgent).toBe(false);
  });

  it('без graceEndsAt — межа endsAt', () => {
    expect(dueOf({ ...dec, graceEndsAt: null }, 'Draft', new Date(2027, 0, 1))?.day).toBe('2027-01-31');
  });

  it('нічого не вигадує: немає періоду, нерозбірна дата, подано/затверджено, закрито, відкрито для документа', () => {
    expect(dueOf(undefined, 'Draft', new Date())).toBeNull();
    expect(dueOf({ ...dec, graceEndsAt: 'not a date' }, 'Draft', new Date())).toBeNull();
    expect(dueOf(dec, 'Submitted', new Date())).toBeNull();
    expect(dueOf(dec, 'Approved', new Date())).toBeNull();
    expect(dueOf({ ...dec, state: 'Closed' }, 'Draft', new Date())).toBeNull();
    expect(dueOf(dec, 'Draft', new Date(), true)).toBeNull();
  });
});

describe('roleLineOf — без «Read-only», коли роль може діяти (вада 7)', () => {
  it.each([
    ['погоджувач, затверджено, може повернути', 'Approved', may({ reopen: true }), 'canReturn'],
    ['редактор, затверджено', 'Approved', none, 'viewApproved'],
    ['редактор, подано', 'Submitted', none, 'viewSubmitted'],
    ['погоджувач, подано', 'Submitted', may({ decide: true }), null],
    ['редактор, чернетка', 'Draft', may({ submit: true }), null],
    ['глядач, чернетка', 'Draft', none, null],
    ['повернуто', 'Rejected', may({ submit: true }), null],
  ] as const)('%s', (_name, status, actions, expected) => {
    expect(roleLineOf(status, actions)).toBe(expected);
  });

  it('шаблон без погодження — рядка ролі немає', () => {
    expect(roleLineOf('Approved', none, true)).toBeNull();
  });
});

describe('потік погоджувача по місяцях (вада 4)', () => {
  it('«Next waiting ›» — наступний після вибраного, по колу; іншого немає — null', () => {
    expect(nextWaitingOf([202603, 202605], 202603)).toBe(202605);
    expect(nextWaitingOf([202603, 202605], 202605)).toBe(202603);
    expect(nextWaitingOf([202603, 202605], 202601)).toBe(202603);
    expect(nextWaitingOf([202605], 202605)).toBeNull();
    expect(nextWaitingOf([], null)).toBeNull();
  });

  it('після Approve — наступний, що чекає, без щойно затвердженого', () => {
    expect(afterApproveOf([202603, 202605], 202603)).toBe(202605);
    expect(afterApproveOf([202605], 202605)).toBeNull();
    expect(afterApproveOf([202601, 202605], 202603)).toBe(202605);
  });
});

describe('stripGlyphOf — стан не лише кольором (вада 1)', () => {
  it('кожен значущий стан має знак; відкритий місяць — без знака', () => {
    expect(['approved', 'submitted', 'returned', 'late', 'locked', 'reopened'].map(stripGlyphOf)).toEqual(['✓', '●', '↩', '!', '🔒', '↺']);
    expect(stripGlyphOf('open')).toBe('');
  });
});
