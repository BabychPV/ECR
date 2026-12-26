import { readFileSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Browser } from '@playwright/test';

/**
 * F157: a long column name is cut after its second line, and nothing of the hidden third line is seen: neither its dots nor its accents.
 *
 * The real style of the grid and the real font on a page of their own, without a document: the case depends only on the width of the
 * column, the size of the letters and the scale of the screen. The hidden part is drawn once in its colour and once transparent; every
 * pixel that differs is seen by a person.
 */
const Style = readFileSync(path.resolve('src/shared/theme/cell-states.css'), 'utf8');
const Fonts = (
  [
    ['cyrillic', 'U+0301, U+0400-045F'],
    ['cyrillic-ext', 'U+0460-052F'],
    ['latin', 'U+0000-00FF, U+2000-206F'],
  ] as const
)
  .map(([set, range]) => {
    const file = readFileSync(path.resolve(`node_modules/@fontsource/ibm-plex-sans/files/ibm-plex-sans-${set}-600-normal.woff2`));

    return `@font-face { font-family: 'IBM Plex Sans'; font-weight: 600; unicode-range: ${range}; src: url(data:font/woff2;base64,${file.toString('base64')}); }`;
  })
  .join('\n');

/** The frame the grid gives a header; colours stand for the tokens of the theme. */
const Frame = `
  * { box-sizing: border-box; }
  :root { --ecr-sunken: #fff; --ecr-text: #000; --ecr-border-strong: #fff; --mantine-font-family-monospace: monospace; }
  body { margin: 0; font-family: 'IBM Plex Sans'; }
  revo-grid, revogr-header { display: block; }
  .rgHeaderCell { position: relative; float: left; display: flex; height: 45px; padding: 0 10px; overflow: hidden; line-height: 45px; }
  .header-content { flex: 0 1 auto; overflow: hidden; white-space: nowrap; }`;

const LongNames = [
  'Ångström Öl Übergang Énergie Àrea Ñandu Ökologie Área Übung',
  'Описание Ёмкости Йодного Йогурта Ёлка Йота Ёмкость Йод',
  'Қоңыр Ғимарат Йод Ёмкость Үйдің Өндіріс Йогурт Ұзақтығы',
];
const ShortNames = ['Öl', 'Йод', 'Fuel'];

/** Long names that differ only at the end (`headerEnds.ts`) are drawn in two pieces: the start gives way, the end stays whole. */
const TwoPieceNames: readonly (readonly [string, string])[] = [
  ['Running hours of the pump,', ' month 11'],
  ['Описание Ёмкости Йодного Йогурта', ' Ёлка 2'],
];

interface Kind {
  readonly id: string;
  readonly html: (name: string) => string;
}

/**
 * Every header `DocumentGrid` can draw (its `columnTemplate` and `requiredHeaderParts`): the asterisk, with or without the number of empty
 * cells; the state of the month, as a text or as a button; the unit; the line "added …".
 */
const Kinds: readonly Kind[] = ['', 'required', 'required+count'].flatMap((need) =>
  ['', 'state', 'state button'].flatMap((state) =>
    ['', 'unit'].flatMap((unit) =>
      ['', 'late'].map((late) => ({
        id: [need, state, unit, late].filter((part) => part !== '').join(', ') || 'name',
        html: (name: string) => {
          const sr = '<span class="ecr-header-sr">, </span>';
          const parts =
            name +
            (need === '' ? '' : '<span class="ecr-header-required"> *</span>') +
            (need === 'required+count' ? '<button type="button" class="ecr-header-required-count">12</button>' : '');
          const tag = state === 'state button' ? 'button' : 'span';
          const inner = state === '' ? parts : `<span>${parts}</span>${sr}<${tag} class="ecr-header-month-status">Submitted</${tag}>`;

          return (
            `<span class="ecr-header-name">${inner}</span>` +
            (unit === '' ? '' : `${sr}<span class="ecr-header-unit">t</span>`) +
            (late === '' ? '' : `${sr}<span class="ecr-header-late">added 05.2026</span>`)
          );
        },
      })),
    ),
  ),
);

const cellOf = (kind: Kind, width: number, who: string, name: string, numeric = false): string =>
  `<div class="rgHeaderCell${numeric ? ' ecr-header-numeric' : ''}" data-who="${kind.id} ${String(width)} px ${who}" style="width:${String(width)}px"><div class="header-content"><span class="ecr-header-two-line">${kind.html(name)}</span></div></div>`;

const pageOf = (fontSize: number, cells: readonly string[]): string =>
  `<style>${Fonts}${Frame} :root { font-size: ${String(fontSize)}px; }</style><style>${Style}</style>` +
  `<revo-grid theme="compact"><revogr-header>${cells.join('')}</revogr-header></revo-grid>`;

interface Seen {
  readonly headers: number;
  readonly problems: readonly string[];
}

async function seen(browser: Browser, scale: number, fontSize: number): Promise<Seen> {
  const context = await browser.newContext({ viewport: { width: 1366, height: 3000 }, deviceScaleFactor: scale });
  try {
    const page = await context.newPage();
    const cells = Kinds.flatMap((kind) =>
      [80, 100, 120].flatMap((width) =>
        [...LongNames, ...ShortNames].map((name) => cellOf(kind, width, name.slice(0, 12), `<span>${name}</span>`)),
      ),
    );
    await page.setContent(pageOf(fontSize, cells));
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(300);

    const headers = await page.evaluate(() =>
      Array.from(document.querySelectorAll<HTMLElement>('.rgHeaderCell')).map((header) => {
        let element = header.querySelector<HTMLElement>('.ecr-header-name') as HTMLElement;
        while (element.firstElementChild !== null) element = element.firstElementChild as HTMLElement;
        const text = element.firstChild as Text;
        let clamp: HTMLElement | null = element;
        while (clamp !== null && getComputedStyle(clamp).webkitLineClamp === 'none') clamp = clamp.parentElement;
        const lines = clamp === null ? 2 : Number(getComputedStyle(clamp).webkitLineClamp);
        const range = document.createRange();
        let line = 0;
        let top = Number.NEGATIVE_INFINITY;
        let hiddenFrom = -1;
        for (let at = 0; at < text.length; at += 1) {
          range.setStart(text, at);
          range.setEnd(text, at + 1);
          const rect = range.getClientRects()[0];
          if (rect === undefined || rect.width === 0 || Math.abs(rect.top - top) < 2) continue;
          top = rect.top;
          line += 1;
          if (line > lines) {
            hiddenFrom = at;
            break;
          }
        }
        const box = header.getBoundingClientRect();
        const inner = parseFloat(getComputedStyle(element).lineHeight);
        const height = (clamp ?? element).getBoundingClientRect().height;
        if (hiddenFrom >= 0) {
          const hidden = document.createElement('i');
          hidden.style.fontStyle = 'inherit';
          hidden.textContent = text.data.slice(hiddenFrom);
          text.data = text.data.slice(0, hiddenFrom);
          element.append(hidden);
        }

        return { who: header.dataset['who'] ?? '', x: box.left, y: box.top, width: box.width, lines: line, cut: hiddenFrom >= 0, height, lineHeight: inner };
      }),
    );
    await page.waitForTimeout(300);
    const drawn = (await page.screenshot()).toString('base64');
    await page.addStyleTag({ content: 'revogr-header i { color: transparent !important; }' });
    await page.waitForTimeout(100);
    const without = (await page.screenshot()).toString('base64');
    const pixels = await page.evaluate(
      async ({ images, areas, ratio }) => {
        const canvases = await Promise.all(
          images.map(async (data) => {
            const image = new Image();
            image.src = `data:image/png;base64,${data}`;
            await image.decode();
            const canvas = document.createElement('canvas');
            canvas.width = image.width;
            canvas.height = image.height;
            const context2d = canvas.getContext('2d') as CanvasRenderingContext2D;
            context2d.drawImage(image, 0, 0);

            return context2d;
          }),
        );

        return areas.map((area) => {
          const [a, b] = canvases.map((c) => c.getImageData(Math.round(area.x * ratio), Math.round(area.y * ratio), Math.round(area.width * ratio), Math.round(45 * ratio)).data);
          let differ = 0;
          for (let at = 0; a !== undefined && b !== undefined && at < a.length; at += 4) if (Math.abs((a[at] ?? 0) - (b[at] ?? 0)) > 24) differ += 1;

          return differ;
        });
      },
      { images: [drawn, without], areas: headers, ratio: scale },
    );

    const problems = headers.flatMap((header, at) => {
      const visible = pixels[at] ?? 0;
      if (visible > 0) return [`${header.who}: ${String(visible)} px of the hidden line are seen`];

      // A name of one line stands in a box of one line, so it stays in the middle of the header.
      return header.lines === 1 && header.height > header.lineHeight * 1.5
        ? [`${header.who}: one line in a box of ${header.height.toFixed(1)} px`]
        : [];
    });

    return { headers: headers.filter((header) => header.cut).length, problems };
  } finally {
    await context.close();
  }
}

for (const scale of [1, 1.25, 1.5]) {
  for (const fontSize of [12, 14]) {
    test(`nothing of the hidden line of a long column name is seen (${String(scale * 100)} %, ${String(fontSize)} px)`, async ({ browser }) => {
      const result = await seen(browser, scale, fontSize);
      expect(result.headers, 'long names that are really cut').toBeGreaterThan(20);
      expect(result.problems, result.problems.join('\n')).toEqual([]);
    });
  }
}

/** What a person sees of an element: its rectangle, cut by every box around it that hides what sticks out. */
test('both pieces of a name that differs at the end are seen, whatever stands next to it', async ({ browser }) => {
  const context = await browser.newContext({ viewport: { width: 1366, height: 3000 } });
  try {
    const page = await context.newPage();
    const cells = Kinds.flatMap((kind) =>
      [120, 160].flatMap((width) =>
        TwoPieceNames.flatMap(([start, end]) =>
          [false, true].map((numeric) =>
            cellOf(
              kind,
              width,
              `${numeric ? 'number ' : ''}${end.trim()}`,
              `<span class="ecr-header-ends"><span class="ecr-header-start">${start}</span><span class="ecr-header-end">${end}</span></span>`,
              numeric,
            ),
          ),
        ),
      ),
    );
    await page.setContent(pageOf(12, cells));
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(300);
    const problems = await page.evaluate(() =>
      Array.from(document.querySelectorAll<HTMLElement>('.rgHeaderCell')).flatMap((header) =>
        ['.ecr-header-start', '.ecr-header-end'].flatMap((piece) => {
          const element = header.querySelector<HTMLElement>(piece) as HTMLElement;
          const whole = element.getBoundingClientRect();
          let { left, right, top, bottom } = whole;
          for (let around = element.parentElement; around !== null; around = around.parentElement) {
            if (getComputedStyle(around).overflow === 'visible') continue;
            const box = around.getBoundingClientRect();
            left = Math.max(left, box.left);
            right = Math.min(right, box.right);
            top = Math.max(top, box.top);
            bottom = Math.min(bottom, box.bottom);
          }
          const seen = whole.height > 0 && bottom - top >= whole.height * 0.75 && right - left >= 12;

          return seen ? [] : [`${header.dataset['who'] ?? ''} ${piece}: ${(right - left).toFixed(0)} x ${(bottom - top).toFixed(0)} of ${whole.width.toFixed(0)} x ${whole.height.toFixed(0)} px`];
        }),
      ),
    );

    expect(problems, problems.join('\n')).toEqual([]);
  } finally {
    await context.close();
  }
});
