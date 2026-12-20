/**
 * Parsing of the user help Markdown (`docs/user/guide/**`) into a simple block tree.
 *
 * ⚠ Own parser, not `marked`/`markdown-it`: the help uses a narrow and stable
 * subset (headings, paragraphs, nested lists, tables, images, links,
 * `**bold**`, `` `code` ``), and a direct new dependency for it would require
 * a license check and an entry per `docs/15-verified-stack.md`. The tree is rendered by
 * React elements (`HelpMarkdown.tsx`) — no `innerHTML`, so help text
 * never becomes markup.
 *
 * ⛔ The heading anchor is built from the section NUMBER ("## 4.13. …" → `s4-13`,
 * "## A3.2. …" → `sa3-2`), not from the text: the three languages mirror each other in numbering,
 * so one map "route → file#anchor" (`app/helpSections.ts`) works for all.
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

/** Heading anchor from its number: `4.13.` → `s4-13`, `A3.2.` → `sa3-2`, `1.` → `s1`. */
export function headingAnchor(text: string): string | undefined {
  const match = /^([A-Za-zА-Яа-я]?\d+(?:\.\d+)*)\.?\s/u.exec(text);
  if (match?.[1] === undefined) return undefined;
  return `s${match[1].toLowerCase().replace(/\./gu, '-')}`;
}

/** Parsing a line into inline elements. */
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
  // Stack of lists by indent: [indent, list].
  const first = ListMarker.exec(lines[start] ?? '');
  const ordered = /\d/u.test(first?.[2] ?? '');
  const root: ListBlock = { kind: 'list', ordered, start: ordered ? Number.parseInt(first?.[2] ?? '1', 10) : 1, items: [] };
  const stack: { indent: number; list: ListBlock }[] = [{ indent: (first?.[1] ?? '').length, list: root }];

  let i = start;
  for (; i < lines.length; i += 1) {
    const line = lines[i] ?? '';
    if (line.trim() === '') {
      // An empty line ends the list unless an indented continuation or a new item follows.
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
        // A different marker kind at the top level — a new list.
        break;
      }
      top?.list.items.push({ inline: parseInline(marker[3] ?? ''), children: [] });
      continue;
    }

    if (/^\s+\S/u.test(line)) {
      // Continuation of an item with an indent.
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

/** Parsing a help Markdown document into blocks. */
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

/** The first level-one heading — the section title. */
export function documentTitle(blocks: readonly Block[]): string | undefined {
  const heading = blocks.find((block) => block.kind === 'heading' && block.level === 1);
  return heading?.kind === 'heading' ? heading.text : undefined;
}

/** Whether the section is for administrators only: the file's first line is `<!-- audience: admin -->`. */
export function isAdminAudience(source: string): boolean {
  return /^﻿?\s*<!--\s*audience:\s*admin\s*-->/u.test(source);
}

function linksIn(inline: readonly Inline[]): string[] {
  return inline.flatMap((node) =>
    node.kind === 'link' ? [node.href, ...linksIn(node.children)] : node.kind === 'strong' ? linksIn(node.children) : [],
  );
}

/**
 * Removes from the contents the links to sections the user does not see.
 *
 * A list item that leads to a hidden section disappears; a list that became empty
 * disappears together with the caption paragraph above it ("Administrators only:").
 * ⚠ This is not protection — the help contains no data — only a clean contents.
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
