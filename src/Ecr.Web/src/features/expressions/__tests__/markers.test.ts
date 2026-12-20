import { afterEach, describe, expect, it, vi } from 'vitest';
import { act } from '@testing-library/react';
import type { DiagnosticInfo } from '@/api/types';
import { loadCatalog } from '@/shared/i18n';
import { markersFor, positionAt } from '../markers';

/**
 * Position of a remark in the editor (`ФВ-9.15a`).
 *
 * ⛔ Three coordinate systems meet here: the server counts an OFFSET in characters from
 * zero, Monaco addresses by line and column from one. An off-by-one error
 * fails nothing: it underlines the neighbouring character, and the person looks for the error not
 * where it is.
 */

const diagnostic = (position: number, length: number): DiagnosticInfo => ({
  code: 'ECR-TMPL-0422',
  message: 'Неочікувана лексема.',
  position,
  length,
});

describe('зміщення в позицію', () => {
  it('нуль — це перший символ першого рядка', () => {
    expect(positionAt('SUM([Jan])', 0)).toEqual({ lineNumber: 1, column: 1 });
  });

  it('колонка рахується від початку СВОГО рядка', () => {
    // ⚠ Not from the start of the text: otherwise every following line would be shifted by
    // the length of all the previous ones, and the underline would run past the right edge.
    expect(positionAt('SUM(\n[Jan])', 6)).toEqual({ lineNumber: 2, column: 2 });
  });

  it('зміщення за кінцем тексту не обрізається', () => {
    // ⛔ "Unexpected end of expression" arrives with a position equal to
    // the text LENGTH: the synthetic `EndOfInput` token. Clipping it would mean
    // underlining the last typed character instead of the empty place after it,
    // i.e. pointing at correct text as if it were the error.
    expect(positionAt('SUM(', 4)).toEqual({ lineNumber: 1, column: 5 });
  });
});

describe('підкреслення', () => {
  it('охоплює рівно стільки символів, скільки сказав сервер', () => {
    const [marker] = markersFor('SUM([Apr])', [diagnostic(5, 3)]);

    expect(marker).toMatchObject({
      startLineNumber: 1,
      startColumn: 6,
      endLineNumber: 1,
      endColumn: 9,
      code: 'ECR-TMPL-0422',
    });
  });

  it('нульова довжина все одно щось підкреслює', () => {
    // ⛔ The server returns all binding-level remarks with a hard-coded
    // `Length = 1` (`ReferenceResolver`, `TypeChecker`, `UnitChecker`), but zero
    // can arrive. An underline zero pixels wide would mean: the remark
    // exists, but there is nothing on screen.
    const [marker] = markersFor('SUM([Apr])', [diagnostic(5, 0)]);

    expect(marker?.endColumn).toBe(7);
    expect(marker?.startColumn).toBe(6);
  });

  it('кожне зауваження отримує своє підкреслення', () => {
    const markers = markersFor('SUM([Apr], [Mai])', [diagnostic(5, 3), diagnostic(12, 3)]);

    expect(markers).toHaveLength(2);
    expect(markers.map((m) => m.startColumn)).toEqual([6, 13]);
  });
});

/**
 * Localisation of the remark text (`Q-303`).
 *
 * ⛔ The server's `diagnostic.message` is an English fallback, not ready
 * text: `Ecr.Expressions` has no access to the string catalogue, so
 * the client localises by `messageKey`/`messageParams` via `t()`. Before this
 * card the underline carried `diagnostic.message` directly: the same
 * RAW UKRAINIAN parser sentence, regardless of the selected interface language.
 */
describe('локалізація тексту зауваження (Q-303)', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    localStorage.clear();
  });

  function stubCatalog(strings: Record<string, string>): void {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        Promise.resolve(
          new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings }), {
            status: 200,
            headers: { 'Content-Type': 'application/json', ETag: '"private-en-1"' },
          }),
        ),
      ),
    );
  }

  it('зауваження з messageKey показує розв`язаний каталогом текст, не сирий message сервера', async () => {
    stubCatalog({ 'expr.unexpectedToken': 'Unexpected token "{token}".' });
    await act(async () => {
      await loadCatalog('en', 'private');
    });

    const withKey: DiagnosticInfo = {
      code: 'ECR-TMPL-0422',
      message: 'Неочікувана лексема.',
      messageKey: 'expr.unexpectedToken',
      messageParams: { token: ')' },
      position: 0,
      length: 1,
    };

    const [marker] = markersFor('SUM(', [withKey]);

    expect(marker?.message).toBe('Unexpected token ")".');
    expect(marker?.message).not.toContain('Неочікувана');
  });

  it('зауваження БЕЗ messageKey (звірка типів/одиниць/посилань) лишає message сервера як є', () => {
    // ⚠ This card deliberately did not touch `ReferenceResolver`/`TypeChecker`/`UnitChecker`
    // (`docs/build/questions/Q-303.md`): their remarks still do not
    // carry a key, and showing their `message` unchanged is the DESIRED behaviour,
    // not an omission.
    const withoutKey: DiagnosticInfo = {
      code: 'ECR-TMPL-4223',
      message: 'Incompatible units.',
      position: 0,
      length: 1,
    };

    const [marker] = markersFor('SUM([Jan])', [withoutKey]);

    expect(marker?.message).toBe('Incompatible units.');
  });
});
