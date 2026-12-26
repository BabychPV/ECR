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

/** The ways `DocumentGrid` draws a header, by what stands next to the name. */
const Kinds: Readonly<Record<string, (name: string) => string>> = {
  name: (name) => `<span class="ecr-header-name"><span>${name}</span></span>`,
  required: (name) => `<span class="ecr-header-name"><span>${name}</span><span class="ecr-header-required"> *</span></span>`,
  unit: (name) => `<span class="ecr-header-name"><span>${name}</span></span><span class="ecr-header-unit">t</span>`,
  late: (name) => `<span class="ecr-header-name"><span>${name}</span></span><span class="ecr-header-late">added 05.2026</span>`,
  state: (name) =>
    `<span class="ecr-header-name"><span><span>${name}</span></span><span class="ecr-header-month-status">Submitted</span></span>`,
  stateAndUnit: (name) =>
    `<span class="ecr-header-name"><span><span>${name}</span></span><span class="ecr-header-month-status">Submitted</span></span><span class="ecr-header-unit">t</span>`,
};

interface Seen {
  readonly headers: number;
  readonly problems: readonly string[];
}

async function seen(browser: Browser, scale: number, fontSize: number): Promise<Seen> {
  const context = await browser.newContext({ viewport: { width: 1366, height: 1200 }, deviceScaleFactor: scale });
  try {
    const page = await context.newPage();
    const cell = (kind: string, width: number, name: string): string =>
      `<div class="rgHeaderCell" data-who="${kind} ${String(width)} px ${name.slice(0, 12)}" style="width:${String(width)}px"><div class="header-content"><span class="ecr-header-two-line">${Kinds[kind]?.(name) ?? ''}</span></div></div>`;
    const cells = Object.keys(Kinds).flatMap((kind) =>
      [80, 100, 120].flatMap((width) => [...LongNames, ...ShortNames].map((name) => cell(kind, width, name))),
    );
    await page.setContent(
      `<style>${Fonts}${Frame} :root { font-size: ${String(fontSize)}px; }</style><style>${Style}</style>` +
        `<revo-grid theme="compact"><revogr-header>${cells.join('')}</revogr-header></revo-grid>`,
    );
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(300);

    const headers = await page.evaluate(() =>
      Array.from(document.querySelectorAll<HTMLElement>('.rgHeaderCell')).map((header) => {
        let element = header.querySelector<HTMLElement>('.ecr-header-name') as HTMLElement;
        while (element.firstElementChild !== null) element = element.firstElementChild as HTMLElement;
        const text = element.firstChild as Text;
        const oneLine = header.querySelector('.ecr-header-late') !== null || (header.querySelector('.ecr-header-month-status') !== null && header.querySelector('.ecr-header-unit') !== null);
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
          if (line > (oneLine ? 1 : 2)) {
            hiddenFrom = at;
            break;
          }
        }
        const box = header.getBoundingClientRect();
        const name = header.querySelector('.ecr-header-name') as HTMLElement;
        const inner = parseFloat(getComputedStyle(element).lineHeight);
        const state = header.querySelector('.ecr-header-month-status')?.getBoundingClientRect().height ?? 0;
        const height = name.getBoundingClientRect().height - state;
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
