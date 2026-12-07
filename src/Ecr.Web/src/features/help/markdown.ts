/**
 * Розбір Markdown довідки користувача (`docs/user/guide/**`) у просте дерево блоків.
 *
 * ⚠ Власний розбір, а не `marked`/`markdown-it`: довідка вживає вузьку й сталу
 * підмножину (заголовки, абзаци, вкладені списки, таблиці, зображення, посилання,
 * `**жирний**`, `` `код` ``), і пряма нова залежність заради неї вимагала б
 * перевірки ліцензії й запису за `docs/15-verified-stack.md`. Дерево рендерить
 * React-елементами (`HelpMarkdown.tsx`) — жодного `innerHTML`, тож текст довідки
 * ніколи не стає розміткою.
 *
 * ⛔ Якір заголовка будується з НОМЕРА розділу («## 4.13. …» → `s4-13`,
 * «## A3.2. …» → `sa3-2`), а не з тексту: три мови дзеркальні за нумерацією,
 * тож одна мапа «маршрут → файл#якір» (`app/helpSections.ts`) працює для всіх.
 */

export type Inline =
  | { kind: 'text'; text: string }
  | { kind: 'strong'; children: Inline[] }
  | { kind: 'code'; text: string }
  | { kind: 'link'; href: string; children: Inline[] }
  | { kind: 'image'; src: string; alt: string };

export interface ListItem {
  inline: Inline[];
  children: ListBlock[];
}

export interface ListBlock {
  kind: 'list';
  ordered: boolean;
  start: number;
  items: ListItem[];
}

export type Block =
  | { kind: 'heading'; level: number; id: string | undefined; inline: Inline[]; text: string }
  | { kind: 'paragraph'; inline: Inline[] }
  | { kind: 'figure'; src: string; alt: string }
  | { kind: 'table'; header: Inline[][]; rows: Inline[][][] }
  | ListBlock;

/** Якір заголовка з його номера: `4.13.` → `s4-13`, `A3.2.` → `sa3-2`, `1.` → `s1`. */
export function headingAnchor(text: string): string | undefined {
  const match = /^([A-Za-zА-Яа-я]?\d+(?:\.\d+)*)\.?\s/u.exec(text);
  if (match?.[1] === undefined) return undefined;
  return `s${match[1].toLowerCase().replace(/\./gu, '-')}`;
}

/** Розбір рядка на вбудовані елементи. */
export function parseInline(source: string): Inline[] {
  const out: Inline[] = [];
  let text = '';
  const flush = (): void => {
    if (text !== '') out.push({ kind: 'text', text });
    text = '';
  };

  let i = 0;
  while (i < source.length) {
    const rest = source.slice(i);

    const image = /^!\[([^\]]*)\]\(([^)\s]+)\)/u.exec(rest);
    if (image) {
      flush();
      out.push({ kind: 'image', alt: image[1] ?? '', src: image[2] ?? '' });
      i += image[0].length;
      continue;
    }

    const link = /^\[([^\]]+)\]\(([^)\s]+)\)/u.exec(rest);
    if (link) {
      flush();
      out.push({ kind: 'link', href: link[2] ?? '', children: parseInline(link[1] ?? '') });
      i += link[0].length;
      continue;
    }

    const strong = /^\*\*(.+?)\*\*/u.exec(rest);
    if (strong) {
      flush();
      out.push({ kind: 'strong', children: parseInline(strong[1] ?? '') });
      i += strong[0].length;
      continue;
    }

    const code = /^`([^`]+)`/u.exec(rest);
    if (code) {
      flush();
      out.push({ kind: 'code', text: code[1] ?? '' });
      i += code[0].length;
      continue;
    }

    text += source.charAt(i);
    i += 1;
  }
  flush();
  return out;
}

const ListMarker = /^(\s*)([-*]|\d+[.)])\s+(.*)$/u;

function splitRow(line: string): string[] {
  return line
    .trim()
    .replace(/^\|/u, '')
    .replace(/\|$/u, '')
    .split('|')
    .map((cell) => cell.trim());
}

function parseList(lines: string[], start: number): { block: ListBlock; next: number } {
  // Стек списків за відступом: [відступ, список].
  const first = ListMarker.exec(lines[start] ?? '');
  const ordered = /\d/u.test(first?.[2] ?? '');
  const root: ListBlock = { kind: 'list', ordered, start: ordered ? Number.parseInt(first?.[2] ?? '1', 10) : 1, items: [] };
  const stack: { indent: number; list: ListBlock }[] = [{ indent: (first?.[1] ?? '').length, list: root }];

  let i = start;
  for (; i < lines.length; i += 1) {
    const line = lines[i] ?? '';
    if (line.trim() === '') {
      // Порожній рядок завершує список, якщо далі не продовження з відступом чи новий пункт.
      const following = lines[i + 1] ?? '';
      if (ListMarker.test(following) || /^\s{2,}\S/u.test(following)) continue;
      break;
    }

    const marker = ListMarker.exec(line);
    if (marker) {
      const indent = (marker[1] ?? '').length;
      const isOrdered = /\d/u.test(marker[2] ?? '');
      let top = stack[stack.length - 1];
      while (top !== undefined && indent < top.indent && stack.length > 1) {
        stack.pop();
        top = stack[stack.length - 1];
      }
      if (top === undefined) break;
      if (indent > top.indent) {
        const parentItem = top.list.items[top.list.items.length - 1];
        if (parentItem === undefined) break;
        const nested: ListBlock = {
          kind: 'list',
          ordered: isOrdered,
          start: isOrdered ? Number.parseInt(marker[2] ?? '1', 10) : 1,
          items: [],
        };
        parentItem.children.push(nested);
        stack.push({ indent, list: nested });
        top = stack[stack.length - 1];
      } else if (indent === stack[0]?.indent && top.list.ordered !== isOrdered && stack.length === 1) {
        // Інший вид маркера на верхньому рівні — новий список.
        break;
      }
      top?.list.items.push({ inline: parseInline(marker[3] ?? ''), children: [] });
      continue;
    }

    if (/^\s+\S/u.test(line)) {
      // Продовження пункту з відступом.
      const top = stack[stack.length - 1];
      const item = top?.list.items[top.list.items.length - 1];
      if (item !== undefined) {
        item.inline.push({ kind: 'text', text: ' ' }, ...parseInline(line.trim()));
        continue;
      }
    }
    break;
  }
  return { block: root, next: i };
}

/** Розбір документа Markdown довідки на блоки. */
export function parseMarkdown(source: string): Block[] {
  const lines = source.replace(/<!--[\s\S]*?-->/gu, '').replace(/\r\n?/gu, '\n').split('\n');
  const blocks: Block[] = [];

  let i = 0;
  while (i < lines.length) {
    const line = lines[i] ?? '';
    const trimmed = line.trim();

    if (trimmed === '') {
      i += 1;
      continue;
    }

    const heading = /^(#{1,6})\s+(.*)$/u.exec(trimmed);
    if (heading) {
      const text = (heading[2] ?? '').trim();
      blocks.push({
        kind: 'heading',
        level: (heading[1] ?? '#').length,
        id: headingAnchor(text),
        inline: parseInline(text),
        text,
      });
      i += 1;
      continue;
    }

    const figure = /^!\[([^\]]*)\]\(([^)\s]+)\)$/u.exec(trimmed);
    if (figure) {
      blocks.push({ kind: 'figure', alt: figure[1] ?? '', src: figure[2] ?? '' });
      i += 1;
      continue;
    }

    if (trimmed.startsWith('|') && /^\|?\s*:?-{2,}/u.test((lines[i + 1] ?? '').trim())) {
      const header = splitRow(trimmed).map(parseInline);
      const rows: Inline[][][] = [];
      i += 2;
      while (i < lines.length && (lines[i] ?? '').trim().startsWith('|')) {
        rows.push(splitRow(lines[i] ?? '').map(parseInline));
        i += 1;
      }
      blocks.push({ kind: 'table', header, rows });
      continue;
    }

    if (ListMarker.test(line)) {
      const { block, next } = parseList(lines, i);
      blocks.push(block);
      i = next;
      continue;
    }

    const paragraph: string[] = [trimmed];
    i += 1;
    while (i < lines.length) {
      const next = lines[i] ?? '';
      const t = next.trim();
      if (t === '' || /^#{1,6}\s/u.test(t) || ListMarker.test(next) || t.startsWith('|') || /^!\[[^\]]*\]\([^)]+\)$/u.test(t)) {
        break;
      }
      paragraph.push(t);
      i += 1;
    }
    blocks.push({ kind: 'paragraph', inline: parseInline(paragraph.join(' ')) });
  }
  return blocks;
}

/** Перший заголовок першого рівня — назва розділу. */
export function documentTitle(blocks: readonly Block[]): string | undefined {
  const heading = blocks.find((block) => block.kind === 'heading' && block.level === 1);
  return heading?.kind === 'heading' ? heading.text : undefined;
}

/** Чи розділ лише для адміністраторів: перший рядок файла — `<!-- audience: admin -->`. */
export function isAdminAudience(source: string): boolean {
  return /^﻿?\s*<!--\s*audience:\s*admin\s*-->/u.test(source);
}

function linksIn(inline: readonly Inline[]): string[] {
  return inline.flatMap((node) =>
    node.kind === 'link' ? [node.href, ...linksIn(node.children)] : node.kind === 'strong' ? linksIn(node.children) : [],
  );
}

/**
 * Прибирає зі змісту посилання на розділи, яких користувач не бачить.
 *
 * Пункт списку, що веде на прихований розділ, зникає; список, що став порожнім,
 * зникає разом з абзацом-підписом над ним («Только для администраторов:»).
 * ⚠ Це не захист — довідка даних не містить, — а лише чистий зміст.
 */
export function withoutHiddenLinks(blocks: readonly Block[], isHidden: (href: string) => boolean): Block[] {
  const out: Block[] = [];
  for (const block of blocks) {
    if (block.kind !== 'list') {
      out.push(block);
      continue;
    }
    const items = block.items.filter((item) => !linksIn(item.inline).some(isHidden));
    if (items.length > 0) {
      out.push({ ...block, items });
      continue;
    }
    const previous = out[out.length - 1];
    if (previous?.kind === 'paragraph') out.pop();
  }
  return out;
}
