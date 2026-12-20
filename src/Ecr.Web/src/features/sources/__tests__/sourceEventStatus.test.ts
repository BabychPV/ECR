import { describe, expect, it } from 'vitest';
import { SourceEventStatuses, statusColor, statusExplanation, statusLabel } from '../sourceEventStatus';
import { readSeedSql } from '@/test/seedSql';

/**
 * Eight event link states (`SourceEventLinkStatus`): each has a name and an explanation in the catalog in all three
 * product languages: otherwise the badge in the event table would show a marked key.
 */
describe('sourceEventStatus', () => {
  const seed = readSeedSql();

  it('вісім станів — рівно ті, що в контракті', () => {
    expect(SourceEventStatuses).toEqual([
      'Synced',
      'Open',
      'Missing',
      'PeriodClosed',
      'PeriodChanged',
      'PeriodNotOpen',
      'Unmapped',
      'RowLimit',
    ]);
  });

  it.each(SourceEventStatuses)('%s: назва й пояснення — власні ключі, у сіді en/ru/kz', (status) => {
    expect(statusLabel(status)).toBe(`⟦sourceEvents.status.${status}⟧`);
    expect(statusExplanation(status)).toBe(`⟦sourceEvents.statusHint.${status}⟧`);

    for (const key of [`sourceEvents.status.${status}`, `sourceEvents.statusHint.${status}`]) {
      for (const lang of ['en', 'ru', 'kz']) {
        expect(seed, `${key} (${lang})`).toMatch(new RegExp(`\\(N'${key.replace(/\./g, '\\.')}',\\s*N'${lang}'`));
      }
    }
  });

  it('кольори — лише токени теми й нейтральний сірий; стан, що просить дії, не сірий', () => {
    const allowed = new Set(['statusSuccess', 'statusWarning', 'statusError', 'gray']);
    for (const status of SourceEventStatuses) expect(allowed.has(statusColor(status))).toBe(true);

    expect(statusColor('Synced')).toBe('statusSuccess');
    expect(statusColor('Missing')).toBe('statusWarning');
    expect(statusColor('Unmapped')).toBe('statusWarning');
    expect(statusColor('RowLimit')).toBe('statusError');
  });
});
