import { describe, expect, it } from 'vitest';
import { headerEnds } from '../headerEnds';

/** The end of each header that has one, as the person reads it. */
const endsOf = (headers: string[]): (string | null)[] => {
  const ends = headerEnds(headers);

  return headers.map((header) => (ends.has(header) ? header.slice(ends.get(header)).trim() : null));
};

describe('headerEnds: the part that tells long headers apart', () => {
  it('is the last words of a series, in any language, never a lone number', () => {
    expect(endsOf(['Working hours of the pump, month 2', 'Working hours of the pump, month 3', 'Working hours of the pump, month 11', 'Working hours of the pump, month 12']))
      .toEqual(['month 2', 'month 3', 'month 11', 'month 12']);
    expect(endsOf(['Продолжительность работы насоса, январь', 'Продолжительность работы насоса, февраль'])).toEqual(['январь', 'февраль']);
    expect(endsOf(['Сорғының жұмыс уақытының ұзақтығы, ай 2', 'Сорғының жұмыс уақытының ұзақтығы, ай 3'])).toEqual(['ай 2', 'ай 3']);
  });

  it('is not needed for short headers, for different ones and for the same header twice', () => {
    expect(endsOf(['January', 'February', 'Fuel m 1', 'Fuel m 2'])).toEqual([null, null, null, null]);
    expect(endsOf(['Running hours of the pump', 'Amount of oil in the tank'])).toEqual([null, null]);
    expect(endsOf(['Running hours of the pump', 'Running hours of the pump'])).toEqual([null, null]);
  });

  it('gives way when the ends themselves are long', () => {
    expect(endsOf(['Fuel consumption of the first boiler house', 'Fuel consumption of the second boiler house'])).toEqual([null, null]);
  });
});
