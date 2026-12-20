import { describe, it, expect, vi, afterEach } from 'vitest';
import { loadCatalog } from '@/shared/i18n';
import { errorCodeText } from '@/shared/ui/problemText';

/**
 * `X-04`: the reason a background job failed - from the catalog by CODE, not the raw
 * `JobStatus.error` (the server's `ex.Message`: a developer's Ukrainian sentence or
 * "Violation of PRIMARY KEY…" on an English screen).
 *
 * ⚠ The catalog is loaded for real here (`loadCatalog` with a
 * mocked `fetch`): without it `hasText` is always `false`, and the "known
 * code → catalog text" test would be empty.
 */

function catalog(strings: Record<string, string>): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify({ languageCode: 'en', revision: 3, strings }), {
          status: 200,
          headers: { 'Content-Type': 'application/json', ETag: '"private-en-3"' },
        }),
      ),
    ),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe('errorCodeText: причина провалу задачі з каталогу', () => {
  it('відомий код — текст каталогу, а не запасний', async () => {
    catalog({ 'err.ECR-PRD-0409': 'The period is closed' });
    await loadCatalog('en', 'private');

    // ⛔ The mutation "always return the fallback" (essentially the old behaviour -
    // no access to the catalog at all) turns this line red.
    expect(errorCodeText('ECR-PRD-0409', 'Export failed')).toBe('The period is closed');
  });

  it('код без рядка в каталозі — запасний текст, а не ⟦err.…⟧', async () => {
    catalog({ 'err.ECR-PRD-0409': 'The period is closed' });
    await loadCatalog('en', 'private');

    // ⛔ The mutation "`t(key)` without `hasText`" gives `⟦err.ECR-JOB-0409⟧` here.
    expect(errorCodeText('ECR-JOB-0409', 'Export failed')).toBe('Export failed');
  });

  it('коду немає (прибирання на старті не записало причини) — запасний текст', () => {
    expect(errorCodeText(null, 'Export failed')).toBe('Export failed');
    expect(errorCodeText(undefined, 'Export failed')).toBe('Export failed');
    expect(errorCodeText('', 'Export failed')).toBe('Export failed');
  });
});
