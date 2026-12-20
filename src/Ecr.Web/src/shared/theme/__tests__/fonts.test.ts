import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, it, expect } from 'vitest';
import { theme } from '../theme';

/**
 * `Q15-01a`: IBM Plex is allowed — **only self-hosted**.
 *
 * ⛔ The customer's condition concerns not the look but the network, and it is the easiest
 * to lose: a single `<link href="https://fonts.googleapis.com/…">` line in
 * `index.html` looks like a speed-up and breaks nothing in the types, in the
 * tests, or on the developer's screen. The consequence would be seen only by an operator in a
 * closed network — as an empty font — and by a third party who would learn the
 * time and address of every login.
 *
 * ⚠ The checks below are deliberately of different kinds: two read the THEME (what the
 * browser selects), two — the SOURCES (where the files come from), one — the font
 * subsets themselves (whether the needed letters are in it). None replaces another.
 */

const webRoot = path.resolve(process.cwd());

function read(relative: string): string {
  return readFileSync(path.join(webRoot, relative), 'utf8');
}

describe('Q15-01a: гарнітура інтерфейсу', () => {
  it('стек починається з IBM Plex, але системний лишається позаду', () => {
    expect(theme.fontFamily ?? '').toMatch(/^"IBM Plex Sans"/);

    /*
     * ⛔ `system-ui` is a separate condition of the response, not a leftover. `font-display: swap`
     * means the FIRST frame of every page is drawn with the fallback stack,
     * while the `.woff2` travels over the network; a stack of `IBM Plex Sans` alone would give the generic
     * `sans-serif` for that time — i.e. Times-like on some systems.
     */
    expect(theme.fontFamily ?? '').toContain('system-ui');
    expect(theme.fontFamily ?? '').toMatch(/sans-serif$/);
  });

  it('моноширинний теж Plex, із системними позаду', () => {
    expect(theme.fontFamilyMonospace ?? '').toMatch(/^"IBM Plex Mono"/);
    expect(theme.fontFamilyMonospace ?? '').toMatch(/monospace$/);
  });

  it('шрифт береться з власної збірки, а не з чужого вузла', () => {
    const entry = read('src/main.tsx');

    expect(entry).toMatch(/@fontsource\/ibm-plex-sans\/400\.css/);
    expect(entry).toMatch(/@fontsource\/ibm-plex-mono\/400\.css/);

    /*
     * ⛔ No external font host — neither in the entry point nor in the page.
     *
     * ⚠ What is searched for is precisely a LINK (`//host`), not a mention of the name: the first
     * version searched for a bare substring and failed on its own comment in
     * `main.tsx`, which explains WHY this host is absent here. A guard that catches
     * an explanation instead of a fact teaches people to remove explanations.
     */
    for (const [name, source] of [
      ['src/main.tsx', entry],
      ['index.html', read('index.html')],
    ] as const) {
      expect(source, name).not.toMatch(/\/\/fonts\.googleapis\.com/);
      expect(source, name).not.toMatch(/\/\/fonts\.gstatic\.com/);
      expect(source, name).not.toMatch(/\/\/use\.typekit\.net|\/\/fonts\.bunny\.net/);
    }
  });

  it('усі оголошені `@font-face` посилаються на локальні файли', () => {
    const css = read('node_modules/@fontsource/ibm-plex-sans/400.css');
    const urls = [...css.matchAll(/url\(([^)]+)\)/g)].map((m) => m[1] ?? '');

    expect(urls.length, 'у файлі підмножин має бути хоч одне посилання').toBeGreaterThan(0);

    for (const url of urls) {
      expect(url, url).toMatch(/^\.\/files\//);
    }
  });
});

describe('Q15-01a: казахські літери покриті підмножинами, а не надією', () => {
  /**
   * Ә Ғ Қ Ң Ө Ұ Ү Һ І and their lowercase forms — a separate requirement from the customer's response.
   *
   * ⛔ Not "Cyrillic is there anyway". The Google/`@fontsource` subsets cut Cyrillic
   * IN HALF: the base one (`cyrillic`) contains neither `Ә`, nor `Ғ`, nor `Қ` — they
   * live in `cyrillic-ext`, which is easy not to include and not to notice, because
   * Ukrainian and Russian text is drawn flawlessly meanwhile. Only a Kazakh
   * user would see it — as empty rectangles.
   */
  const Kazakh = [
    0x04d8, 0x04d9, // Ә ә
    0x0492, 0x0493, // Ғ ғ
    0x049a, 0x049b, // Қ қ
    0x04a2, 0x04a3, // Ң ң
    0x04e8, 0x04e9, // Ө ө
    0x04b0, 0x04b1, // Ұ ұ
    0x04ae, 0x04af, // Ү ү
    0x04ba, 0x04bb, // Һ һ
    0x0406, 0x0456, // І і
  ];

  /** All code points declared by at least one `@font-face` of this file. */
  function declaredRanges(css: string): readonly (readonly [number, number])[] {
    return [...css.matchAll(/unicode-range:\s*([^;]+);/g)].flatMap((match) =>
      (match[1] ?? '')
        .split(',')
        .map((part) => part.trim())
        .map((part) => {
          const span = /^U\+([0-9A-F]+)-([0-9A-F]+)$/i.exec(part);
          if (span !== null) {
            return [parseInt(span[1] ?? '', 16), parseInt(span[2] ?? '', 16)] as const;
          }

          const one = /^U\+([0-9A-F]+)$/i.exec(part);
          if (one !== null) {
            const code = parseInt(one[1] ?? '', 16);

            return [code, code] as const;
          }

          // ⚠ Not `return []`: an unfamiliar record form must FAIL, not silently
          // reduce coverage — otherwise a change of the fontsource format would make this
          // check green and empty.
          throw new Error(`незнайома форма unicode-range: «${part}»`);
        }),
    );
  }

  it.each(['400', '500', '600', '700'])('IBM Plex Sans, вага %s', (weight) => {
    const ranges = declaredRanges(read(`node_modules/@fontsource/ibm-plex-sans/${weight}.css`));

    expect(ranges.length, 'діапазонів не знайдено — файл підмножин змінив форму').toBeGreaterThan(0);

    for (const code of Kazakh) {
      const covered = ranges.some(([from, to]) => code >= from && code <= to);

      expect(
        covered,
        `U+${code.toString(16).toUpperCase().padStart(4, '0')} (${String.fromCodePoint(code)}) не покрито жодною підмножиною ваги ${weight}`,
      ).toBe(true);
    }
  });

  it('IBM Plex Mono, вага 400', () => {
    const ranges = declaredRanges(read('node_modules/@fontsource/ibm-plex-mono/400.css'));

    for (const code of Kazakh) {
      const covered = ranges.some(([from, to]) => code >= from && code <= to);

      expect(
        covered,
        `U+${code.toString(16).toUpperCase().padStart(4, '0')} (${String.fromCodePoint(code)}) не покрито`,
      ).toBe(true);
    }
  });
});
