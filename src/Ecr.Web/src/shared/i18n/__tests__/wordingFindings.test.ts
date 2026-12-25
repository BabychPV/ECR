import { afterEach, describe, expect, it, vi } from 'vitest';
import { loadCatalog, t } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';

/** A tester's findings over the wording: «January, February, March….», «1 rows», «Rejected … by» on a month called «Returned». */
const strings = { months: 'Months: {names}.', left: 'Left in {place}. Next: {names}...', plain: '{count} of {total}.' };

afterEach(() => vi.unstubAllGlobals());

describe('wording', () => {
  it('a list cut short ends the sentence itself; every other sentence keeps its ending', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ language: 'en', revision: 1, strings }), { status: 200, headers: { 'Content-Type': 'application/json' } })));
    await loadCatalog('en', 'public');

    expect(t('months', { names: 'January, February, March…' })).toBe('Months: January, February, March…');
    expect(t('months', { names: 'January, February' })).toBe('Months: January, February.');
    expect(t('left', { place: 'Tank park…', names: 'A' })).toBe('Left in Tank park… Next: A...');
    expect(t('plain', { count: 1, total: 2 })).toBe('1 of 2.');
  });

  it.each(['permits.page.totals.rows', 'permits.page.table.note', 'permits.page.table.sumAll', 'permits.page.paste.summary', 'permits.page.paste.add', 'permits.page.paste.done'])('%s reads right with one row', (key) => {
    expect(Catalog[key]).toBeDefined();
    expect(Catalog[key]?.replace(/\{(count|rows)\}/g, '1')).not.toMatch(/\b1 rows\b/);
  });

  it('the banner of a returned sheet uses the word of its state', () => {
    expect(Catalog['status.sheet.Rejected']).toBe('Returned');
    expect(Catalog['document.banner.rejectedBy']).toMatch(/^Returned\b/);
  });
});
