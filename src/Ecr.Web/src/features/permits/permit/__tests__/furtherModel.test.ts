import { describe, expect, it, vi } from 'vitest';
import { foldedFields, furtherBody, furtherErrors, missingFields, valuesOf, type FurtherField } from '../furtherModel';

/** Rules of the header fields without a role: they mirror `PermitFurtherFields` on the server. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => key,
}));

const field = (code: string, dataType: string, over: Partial<FurtherField> = {}): FurtherField => ({
  code, nameL10n: { en: code }, dataType, required: false, value: null, ...over,
});

describe('furtherErrors', () => {
  it.each([
    ['String', '  ', true, 'permits.further.required'],
    ['String', '  ', false, undefined],
    ['Bool', '', true, undefined],
    ['Decimal', 'abc', false, 'permits.further.number'],
    ['Decimal', '1,5', false, undefined],
    ['Int', '1.5', false, 'permits.further.integer'],
    ['Int', '-12', false, undefined],
    ['Decimal', '-0.1234567890123456', false, undefined],
    ['Decimal', '0012.500000000000000000', false, undefined],
    ['Decimal', '0.12345678901234567', false, 'permits.further.numberTooLong'],
    ['Decimal', '1e-17', false, 'permits.further.numberTooLong'],
    ['Decimal', '123456789012345678.12345678901', false, 'permits.further.numberTooLong'],
    ['Int', '1234567890123456789', false, 'permits.further.numberTooLong'],
  ])('%s "%s", required %s', (dataType, value, required, error) => {
    expect(furtherErrors([field('A', dataType, { required })], { A: value })['A']).toBe(error);
  });
});

it('the body keeps every digit, writes a decimal point, clears with an empty text and says "No" for an untouched required flag', () => {
  const fields = [field('Rate', 'Decimal'), field('Comma', 'Decimal'), field('Note', 'String'), field('Must', 'Bool', { required: true }), field('May', 'Bool')];
  expect(furtherBody(fields, { Rate: '0.1234567890123456', Comma: '1,5', Note: ' ', Must: '', May: '' })).toEqual({
    Rate: '0.1234567890123456', Comma: '1.5', Note: '', Must: 'false', May: '',
  });
});

it('a renewal asks for every required field without a value, flags too', () => {
  const fields = [field('A', 'String', { required: true }), field('B', 'Bool', { required: true }), field('C', 'String', { required: true, value: 'x' }), field('D', 'String')];
  expect(missingFields(fields).map((f) => f.code)).toEqual(['A', 'B']);
  expect(valuesOf(fields)).toEqual({ A: '', B: '', C: 'x', D: '' });
});

it('only a long list folds, and never a filled or a required field', () => {
  const empty = Array.from({ length: 7 }, (_, i) => field(`E${String(i)}`, 'String'));
  const kept = [field('Filled', 'String', { value: 'x' }), field('Must', 'String', { required: true })];
  expect(foldedFields([...empty, ...kept]).map((f) => f.code)).toEqual(empty.map((f) => f.code));
  expect(foldedFields([...empty.slice(1), ...kept])).toEqual([]);
});
