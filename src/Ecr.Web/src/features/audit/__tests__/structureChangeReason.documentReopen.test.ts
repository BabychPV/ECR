import { describe, it, expect } from 'vitest';
import { structureChangeReasonText } from '@/features/audit/structureChangeReason';
import { authorName } from '@/features/audit/authorOptions';
import { formatDateTime } from '@/shared/format/datetime';
import { siteMomentText } from '@/shared/siteMoment';

/**
 * F13-p213 (i5): the «Structure» journal for a month opened for a single document.
 *
 * ⛔ Auto-close by the states job showed «User #0 (no longer exists)» and a raw «Expired»; the reopen record did not say
 * UNTIL WHEN. Now the server writes `document.reopen.audit.*` envelopes, the deadline is ISO, which the client shows in the reader's locale;
 * author `0` is the conventional system Id in jobs (`PeriodStateJob.SystemUserId`) — «System».
 */
describe('журнал структури: місяць для одного документа', () => {
  it('відкриття — ключ каталогу зі строком у локалі читача і причиною', () => {
    const until = '2026-02-10T18:00:00Z';
    const shown = structureChangeReasonText(
      JSON.stringify({ k: 'document.reopen.audit.reopened', p: { reason: 'Лист №17', until } }),
    );

    expect(shown).toContain('document.reopen.audit.reopened');
    expect(shown).toContain(formatDateTime(until));
    expect(shown).not.toContain(until);
    expect(shown).toContain('Лист №17');
  });

  /*
   * ✎ debt-1109 i4-P3: the deadline — in SITE time, like the Periods tab row (`siteMomentText`), not in the reader's zone.
   * ⛔ Red without the fix: display went through `formatDateTime` in the browser zone, and `zone` got into the parameters as is.
   */
  it('відкриття з поясом майданчика — строк у часі сайту', () => {
    const until = '2026-11-09T19:00:00Z';
    const shown = structureChangeReasonText(
      JSON.stringify({ k: 'document.reopen.audit.reopened', p: { reason: 'R', until, zone: 'Asia/Tokyo' } }),
    );

    expect(shown).toContain(`until=${siteMomentText(until, 'Asia/Tokyo') ?? ''}`);
    // 19:00Z in Tokyo is already the next day: the site's date, not the reader's (the test environment is UTC).
    expect(shown).toMatch(/Nov 10, 2026/u);
    expect(shown).not.toContain('zone=');
  });

  it.each(['document.reopen.audit.closedExpired', 'document.reopen.audit.closedReplaced', 'document.reopen.audit.closedManually'])(
    'закриття %s — ключ каталогу, не сирий JSON',
    (key) => {
      const shown = structureChangeReasonText(JSON.stringify({ k: key }));

      expect(shown).toContain(key);
      expect(shown).not.toContain('{"k"');
    },
  );

  it('автор 0 — «Система», а не «користувач #0 (більше не існує)»', () => {
    expect(authorName({ changedByUserId: 0, changedByDisplayName: null })).toContain('audit.systemActor');
    expect(authorName({ changedByUserId: 3, changedByDisplayName: null })).toContain('audit.userGone');
  });

  it('PSS-24: автор -1 (невдалий вхід під невідомим іменем) — «Вхід не виконано», а не «користувач #-1»', () => {
    const shown = authorName({ changedByUserId: -1, changedByDisplayName: null });

    expect(shown).toContain('audit.anonymousActor');
    expect(shown).not.toContain('audit.userGone');
  });
});
