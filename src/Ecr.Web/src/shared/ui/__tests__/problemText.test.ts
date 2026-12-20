import { describe, it, expect } from 'vitest';
import { EcrApiError } from '@/api/client';
import { problemText } from '@/shared/ui/problemText';

/**
 * Human decision (2026-09-20): «remove Ukrainian — it must depend on the
 * chosen language».
 *
 * ⛔ What is proven here and why this way. The product has three languages (`D-95`: en, ru,
 * kz), Ukrainian is not among them — yet server sentences were written in it. The temptation
 * is to detect the language of the text. This cannot be done honestly: Russian
 * catalog text is also Cyrillic, Kazakh even more so, and a check «there is
 * Cyrillic → hide» would hide exactly what must be shown.
 *
 * ⚠ So the rule relies on a RESPONSE MARKER, not on the text: `messageKey`
 * means the server built `detail` from the catalog in the user's language. The test
 * below checks exactly this distinction — on the same text, only with
 * the marker and without it.
 */

function problem(extra: Partial<ConstructorParameters<typeof EcrApiError>[0]>): EcrApiError {
  return new EcrApiError({
    title: 'Conflict',
    status: 409,
    errorCode: 'ECR-PRD-4223',
    correlationId: 'cid-1',
    detail: 'Період закрито — спершу відкрийте період.',
    ...extra,
  });
}

describe('problemText: що можна показати людині', () => {
  it('є messageKey — подробиця показується', () => {
    const shown = problemText(problem({ extensions2: { messageKey: 'err.x' } }));

    expect(shown.detail).toBe('Період закрито — спершу відкрийте період.');
    expect(shown.suppressed).toBeNull();
  });

  it('немає messageKey — та сама подробиця НЕ показується', () => {
    /*
     * ⛔ The main assertion. The text is the same as above — the difference is only in the
     * marker. If the rule relied on language, both cases would behave
     * identically, and the test would be empty.
     */
    const shown = problemText(problem({}));

    expect(shown.detail).toBeNull();
    expect(shown.suppressed).toBe('Період закрито — спершу відкрийте період.');
  });

  it('назва проблеми лишається завжди — користувач не лишається без пояснення', () => {
    expect(problemText(problem({})).title).toBe('Conflict');
    expect(problemText(problem({})).code).toBe('ECR-PRD-4223');
    expect(problemText(problem({})).correlationId).toBe('cid-1');
  });

  it('відмову склав сам КЛІЄНТ (status 0) — подробиця показується без messageKey', () => {
    /*
     * ⛔ Not an «as long as it passes» exception. `RenderErrorScreen` composes its failures
     * from an English LITERAL deliberately: exactly when the screen failed to render,
     * the catalog may be unavailable, and going to it would give `⟦…⟧`
     * instead of an explanation. `status === 0` is the only property by which a client-side
     * failure differs from a server one: it has no response code, because
     * there is no response itself.
     */
    const shown = problemText(
      problem({ status: 0, detail: 'The application hit an internal error.' }),
    );

    expect(shown.detail).toBe('The application hit an internal error.');
    expect(shown.suppressed).toBeNull();
  });

  it('заголовок, що прийшов КЛЮЧЕМ, перетворюється на текст', () => {
    /*
     * ⚠ There is one such case: a `401` without a body is born on the client, and
     * `shared/i18n` imports `apiFetchIfChanged` from the same file — a call to
     * `t()` there would close a module cycle. So the client puts the key, and the
     * presentation layer resolves it.
     */
    const shown = problemText(problem({ title: 'err.ECR-AUTH-0401.signInRequired' }));

    expect(shown.title).not.toBe('err.ECR-AUTH-0401.signInRequired');
    expect(shown.title).toContain('err.ECR-AUTH-0401.signInRequired');
  });

  it('людський заголовок ключем не вважається', () => {
    // ⛔ Otherwise any problem title would turn into a marked key
    // `⟦…⟧` on screen.
    expect(problemText(problem({ title: 'Conflict' })).title).toBe('Conflict');
  });

  it('не наша відмова — жодного тексту на екран', () => {
    /*
     * ⚠ `TypeError`, network errors, text from a foreign
     * library land here. None of this is translated or meant for the user, so
     * the catalog title goes on screen, and the message itself goes to diagnostics.
     */
    const shown = problemText(new Error('Failed to fetch'));

    expect(shown.detail).toBeNull();
    expect(shown.suppressed).toBe('Error: Failed to fetch');
    expect(shown.code).toBeNull();
  });
});
