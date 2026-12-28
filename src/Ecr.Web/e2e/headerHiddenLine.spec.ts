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
const Style = ['src/shared/theme/cell-states.css', 'src/features/grid/cellEditors.css']
  .map((file) => readFileSync(path.resolve(file), 'utf8'))
  .join('\n');
/** Chrome 161 on GitHub did not apply the `scroll-state` queries of an earlier repair: the header may not depend on container queries. */
const StyleWithoutQueries = Style.replace(/@container [^{]+/g, '@container (width < 0px) ');
/** The lines of a name are this many em apart. */
const Pitch = 1.1;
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
          const inner = state === '' ? parts : `<span>${parts}</span>${sr}<${tag} class="ecr-header-month-status${state === 'state button' ? ' ecr-header-month-status--action' : ''}">Submitted</${tag}>`;

          return (
            `<span class="ecr-header-name">${inner}</span>` +
            (unit === '' ? '' : `${sr}<span class="ecr-header-unit">10³ m³</span>`) +
            (late === '' ? '' : `${sr}<span class="ecr-header-late">Added after the approval</span>`)
          );
        },
      })),
    ),
  ),
);

const cellOf = (kind: Kind, width: number, who: string, name: string, numeric = false): string =>
  `<div class="rgHeaderCell${numeric ? ' ecr-header-numeric' : ''}" data-who="${kind.id} ${String(width)} px ${who}" style="width:${String(width)}px"><div class="header-content"><span class="ecr-header-two-line">${kind.html(name)}</span></div></div>`;

const pageOf = (fontSize: number, cells: readonly string[], font?: string): string =>
  `<style>${Fonts}${Frame} :root { font-size: ${String(fontSize)}px; } ${font === undefined ? '' : `body { font-family: ${font}; }`}</style><style>${font === undefined ? Style : StyleWithoutQueries}</style>` +
  `<revo-grid theme="compact"><revogr-header>${cells.join('')}</revogr-header></revo-grid>`;

interface Seen {
  readonly headers: number;
  readonly problems: readonly string[];
}

async function seen(browser: Browser, scale: number, fontSize: number, font?: string): Promise<Seen> {
  const context = await browser.newContext({ viewport: { width: 1366, height: 3000 }, deviceScaleFactor: scale });
  try {
    const page = await context.newPage();
    const cells = Kinds.flatMap((kind) =>
      [80, 100, 120].flatMap((width) =>
        [...LongNames, ...ShortNames].map((name) => cellOf(kind, width, name.slice(0, 12), `<span>${name}</span>`)),
      ),
    );
    await page.setContent(pageOf(fontSize, cells, font));
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(300);

    const headers = await page.evaluate((pitch) =>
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
        const tops: number[] = [];
        for (let at = 0; at < text.length; at += 1) {
          range.setStart(text, at);
          range.setEnd(text, at + 1);
          const rect = range.getClientRects()[0];
          if (rect === undefined || rect.width === 0 || Math.abs(rect.top - top) < 2) continue;
          top = rect.top;
          line += 1;
          tops.push(rect.top);
          if (line > lines) {
            hiddenFrom = at;
            break;
          }
        }
        const box = header.getBoundingClientRect();
        const inner = parseFloat(getComputedStyle(element).fontSize) * pitch;
        const height = (clamp ?? element).getBoundingClientRect().height;
        const apart = lines > 1 && tops.length > 1 ? (tops[1] ?? 0) - (tops[0] ?? 0) : inner;
        // The hint with the whole name is shown for a name that is cut, and `truncationTooltip.ts` asks the height.
        const overflows = clamp !== null && clamp.scrollHeight - clamp.clientHeight > 1;
        if (hiddenFrom >= 0) {
          const hidden = document.createElement('i');
          hidden.style.fontStyle = 'inherit';
          hidden.textContent = text.data.slice(hiddenFrom);
          text.data = text.data.slice(0, hiddenFrom);
          element.append(hidden);
        }

        return { who: header.dataset['who'] ?? '', x: box.left, y: box.top, width: box.width, lines: line, cut: hiddenFrom >= 0, height, lineHeight: inner, apart, overflows };
      }), Pitch);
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

      if (Math.abs(header.apart - header.lineHeight) > 1) return [`${header.who}: lines ${header.apart.toFixed(1)} px apart, not ${header.lineHeight.toFixed(1)}`];
      if (header.overflows !== header.cut) return [`${header.who}: ${header.cut ? 'cut, but no hint' : 'whole, but counts as cut'}`];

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

// Fonts with other measures, as the grid gets them when its own font isn't there; and no container queries.
for (const font of ['Arial', "'Times New Roman'", 'Verdana', "'DejaVu Sans'"]) {
  test(`nothing of the hidden line is seen in another font, without container queries (${font})`, async ({ browser }) => {
    const result = await seen(browser, 1, 12, font);
    expect(result.headers, 'long names that are really cut').toBeGreaterThan(20);
    expect(result.problems, result.problems.join('\n')).toEqual([]);
  });
}

const twoPieces = (start: string, end: string): string =>
  `<span class="ecr-header-ends"><span class="ecr-header-start">${start}</span><span class="ecr-header-end">${end}</span></span>`;

for (const fontSize of [12, 14]) {
  test(`the name and everything next to it are seen in every kind of header (${String(fontSize)} px)`, async ({ browser }) => {
    const context = await browser.newContext({ viewport: { width: 1366, height: 4000 } });
    try {
      const page = await context.newPage();
      const names = [
        ...TwoPieceNames.map(([start, end]) => [`two pieces${end}`, twoPieces(start, end)] as const),
        ...[LongNames[0] ?? '', ShortNames[2] ?? ''].map((name) => [name.slice(0, 12), `<span class="whole">${name}</span>`] as const),
      ];
      const cells = Kinds.flatMap((kind) =>
        [120, 160].flatMap((width) =>
          names.flatMap(([who, name]) => [false, true].map((numeric) => cellOf(kind, width, `${numeric ? 'number ' : ''}${who}`, name, numeric))),
        ),
      );
      await page.setContent(pageOf(fontSize, cells));
      await page.evaluate(() => document.fonts.ready);
      await page.waitForTimeout(300);
      const problems = await page.evaluate((pitch) => {
        const parts = ['whole', 'ecr-header-start', 'ecr-header-end', 'ecr-header-required', 'ecr-header-required-count', 'ecr-header-month-status', 'ecr-header-unit', 'ecr-header-late'];

        return Array.from(document.querySelectorAll<HTMLElement>('.rgHeaderCell')).flatMap((header) =>
          Array.from(header.querySelectorAll<HTMLElement>(parts.map((part) => `.${part}`).join(','))).flatMap((element) => {
            // The first line of the text, cut by every box around it that hides what sticks out.
            const range = document.createRange();
            range.selectNodeContents(element);
            const line = range.getClientRects()[0];
            const own = element.getBoundingClientRect();
            // Of the counter its ring is seen too, not only the number.
            const ring = element.classList.contains('ecr-header-required-count');
            const style = getComputedStyle(element);
            // The lines of the name are as high as they are apart: its `line-height` holds the hidden line off.
            const height = ring ? own.height : element.classList.contains('whole') ? parseFloat(style.fontSize) * pitch : parseFloat(style.lineHeight) || own.height;
            const middle = line === undefined || ring ? (own.top + own.bottom) / 2 : (line.top + line.bottom) / 2;
            let { left, right } = own;
            let top = middle - height / 2;
            let bottom = middle + height / 2;
            for (let around: HTMLElement | null = element; around !== null; around = around.parentElement) {
              // Each side by its own: a box with `clip visible` cuts at the sides only.
              const { overflowX, overflowY } = getComputedStyle(around);
              const box = around.getBoundingClientRect();
              if (overflowX !== 'visible') {
                left = Math.max(left, box.left);
                right = Math.min(right, box.right);
              }
              if (overflowY !== 'visible') {
                top = Math.max(top, box.top);
                bottom = Math.min(bottom, box.bottom);
              }
            }
            // The end stays whole, the start gives way to it: next to a counter in a narrow column down to nothing.
            const giveWay = element.classList.contains('ecr-header-start') && header.querySelector('.ecr-header-required-count') !== null;
            const wide = giveWay ? 0 : element.classList.contains('ecr-header-end') ? own.width - 1 : Math.min(own.width - 1, 12);
            // A unit cut by its ellipsis is another unit.
            const cut = element.classList.contains('ecr-header-unit') && element.scrollWidth > element.clientWidth;
            const seen = !cut && line !== undefined && bottom - top >= (ring ? height - 0.5 : height * 0.9) && right - left >= wide;

            return seen ? [] : [`${header.dataset['who'] ?? ''} ${element.className}: ${(right - left).toFixed(0)} x ${(bottom - top).toFixed(1)} of ${own.width.toFixed(0)} x ${height.toFixed(1)} px`];
          }),
        );
      }, Pitch);

      expect(problems, problems.join('\n')).toEqual([]);
    } finally {
      await context.close();
    }
  });
}

/** Names whose letters are higher than their line, in one line, in two, longer than two, and in two pieces. */
const HighNames = ['Ångström Öl Übergang Énergie Àrea', 'Ёмкость Йодного Йогурта Ёлка Йота', 'Йод Ёлка', 'Йод', 'Öl'];

/**
 * F220: the headers as they are drawn, and once more with boxes that cut nothing; the pixels that come are what a person doesn't see.
 * `right`: the last 11 px of the header, where the dots of a right-aligned name are; `high`: the letters themselves, above and below.
 */
async function cutOff(browser: Browser, fontSize: number, numeric: boolean): Promise<{ readonly headers: number; readonly high: readonly string[]; readonly right: number }> {
  const context = await browser.newContext({ viewport: { width: 1366, height: 4000 } });
  try {
    const page = await context.newPage();
    const names = [...HighNames.map((name) => [name.slice(0, 9), `<span>${name}</span>`] as const), ['two pieces', twoPieces('Ёлка', ' Й2')] as const];
    const cells = Kinds.flatMap((kind) => [80, 100, 120].flatMap((width) => names.map(([who, name]) => cellOf(kind, width, who, name, numeric))));
    await page.setContent(pageOf(fontSize, cells));
    // Only the name is compared.
    await page.addStyleTag({ content: '.ecr-header-unit, .ecr-header-late, .ecr-header-month-status, .ecr-header-required, .ecr-header-required-count { visibility: hidden; }' });
    await page.evaluate(() => document.fonts.ready);
    const areas = await page.evaluate(() =>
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
        for (let at = 0; at < text.length; at += 1) {
          range.setStart(text, at);
          range.setEnd(text, at + 1);
          const rect = range.getClientRects()[0];
          if (rect === undefined || rect.width === 0 || Math.abs(rect.top - top) < 2) continue;
          top = rect.top;
          line += 1;
          if (line <= lines) continue;
          const hidden = document.createElement('i');
          Object.assign(hidden.style, { fontStyle: 'inherit', color: 'transparent' });
          hidden.textContent = text.data.slice(at);
          text.data = text.data.slice(0, at);
          element.append(hidden);
          break;
        }
        const box = header.getBoundingClientRect();

        return { who: header.dataset['who'] ?? '', x: box.left, y: box.top, width: box.width };
      }),
    );
    const boxes = 'revogr-header .rgHeaderCell *';
    const drawn = (await page.screenshot()).toString('base64');
    // Up and down first: the lines and their dots stay where they are, so every pixel that comes was cut.
    const upAndDown = await page.addStyleTag({ content: `${boxes} { min-width: 0 !important; overflow: clip visible !important; }` });
    const high = (await page.screenshot()).toString('base64');
    await upAndDown.evaluate((style) => { style.textContent = ''; });
    await page.addStyleTag({ content: `${boxes} { min-width: 0 !important; overflow: clip !important; overflow-clip-margin: 20px !important; }` });
    const free = (await page.screenshot()).toString('base64');
    const cut = await page.evaluate(
      async ({ images, headers }) => {
        const drawings = await Promise.all(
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

        return headers.map((area) => {
          const [now, tall, all] = drawings.map((drawing) => drawing.getImageData(area.x, area.y, area.width, 45).data);
          let up = 0;
          let right = 0;
          for (let at = 0; at < (now?.length ?? 0); at += 4) {
            const seen = now?.[at] ?? 0;
            if (seen - (tall?.[at] ?? 0) > 24) up += 1;
            if ((at / 4) % area.width >= area.width - 11 && Math.abs(seen - (all?.[at] ?? 0)) > 24) right += 1;
          }

          return { up, right };
        });
      },
      { images: [drawn, high, free], headers: areas },
    );

    return {
      headers: areas.length,
      high: areas.flatMap((area, at) => ((cut[at]?.up ?? 0) > 0 ? [`${area.who}: ${String(cut[at]?.up)} px`] : [])),
      right: cut.filter((header) => header.right > 0).length,
    };
  } finally {
    await context.close();
  }
}

// `right`: as many as before F220. The dots of a cut name of a number column slide out at the right; that is a question of its own.
for (const [fontSize, numeric, right] of [[12, false, 0], [12, true, 180], [14, false, 0], [14, true, 104]] as const) {
  test(`F220: the tops of high letters are seen in every kind of header (${String(fontSize)} px, ${numeric ? 'number' : 'text'})`, async ({ browser }) => {
    const cut = await cutOff(browser, fontSize, numeric);
    expect(cut.headers).toBe(Kinds.length * 3 * 6);
    expect(cut.high.length, cut.high.join('\n')).toBe(0);
    expect(cut.right, 'headers that lose something at the right edge').toBeLessThanOrEqual(right);
  });
}
