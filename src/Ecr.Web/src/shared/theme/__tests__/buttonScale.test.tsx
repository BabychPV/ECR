import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { Button, MantineProvider, SegmentedControl } from '@mantine/core';
import { theme } from '../theme';

/**
 * The button rule guard (`docs/design/ui-conventions.md`, "Buttons";
 * `src/shared/theme/controls.css`).
 *
 * ⛔ Why it is needed. The scale is held by CSS (`controls.css`), but CSS does not see
 * WHICH size a screen chose. Until 2026-10-06 the code had four button heights
 * (`sm`, `xs`, `compact-sm`, `compact-xs`) and in one document panel the neighbours
 * differed (a human screenshot: "the export button looks bigger"). Here is
 * a ban on what would split them again: a size outside the scale and manual height,
 * padding, font or radius on the button itself.
 *
 * ⚠ Parsing is not a "up to `>`" regular expression but a bracket counter: the attribute
 * `onClick={() => a > b}` contains `>`, and a regex would cut the tag at it,
 * silently skipping the rest of the attributes (a false "clean").
 */

const SrcRoot = path.resolve(process.cwd(), 'src');

/** The sizes allowed by the scale; a missing `size` = `sm` (the theme default). */
const AllowedSize: Readonly<Record<string, readonly string[]>> = {
  Button: ['"xs"', '"md"'],
  SegmentedControl: ['"xs"'],
  // `input-*` is a Mantine service size for icons inside a field (`PeriodPicker`).
  ActionIcon: ['"sm"', '{`input-${size}`}'],
};

/** The props by which a screen would cut a button out of the scale. */
const ForbiddenProps = ['styles', 'h', 'mih', 'mah', 'fz', 'fw', 'px', 'py', 'p', 'radius', 'lh'];

/** `style` may carry layout (`flexShrink`), but not size, padding or font. */
const ForbiddenStyle = /\b(height|minHeight|padding\w*|font\w*|lineHeight|borderRadius)\s*:/;

interface Tag {
  readonly file: string;
  readonly line: number;
  readonly component: string;
  readonly attrs: string;
}

function sourceFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return name === '__tests__' ? [] : sourceFiles(full);
    return name.endsWith('.tsx') ? [full] : [];
  });
}

/** The attributes of an opening tag: up to `>` or `/>` at zero bracket depth and outside strings. */
function attrsFrom(text: string, start: number): string {
  let depth = 0;
  let quote: string | null = null;

  for (let i = start; i < text.length; i += 1) {
    const ch = text[i];

    if (quote !== null) {
      if (ch === quote && text[i - 1] !== '\\') quote = null;
      continue;
    }
    if (ch === '"' || ch === "'" || ch === '`') quote = ch;
    else if (ch === '{') depth += 1;
    else if (ch === '}') depth -= 1;
    else if (ch === '>' && depth === 0) return text.slice(start, text[i - 1] === '/' ? i - 1 : i);
  }

  return text.slice(start);
}

function tagsOf(file: string, text: string): Tag[] {
  const tags: Tag[] = [];

  for (const match of text.matchAll(/<(Button|ActionIcon|SegmentedControl)(?=[\s/>])/g)) {
    const at = match.index ?? 0;
    tags.push({
      file: path.relative(SrcRoot, file),
      line: text.slice(0, at).split('\n').length,
      component: match[1] ?? '',
      attrs: attrsFrom(text, at + match[0].length),
    });
  }

  return tags;
}

/**
 * The TOP-level props of a tag: `name` → `"…"` | `{…}` (with braces) | `true`.
 *
 * ⚠ Zero depth only: `leftSection={<Icon size={14} />}` carries `size`
 * inside, and it relates to the icon, not the button.
 */
function propsOf(attrs: string): Map<string, string> {
  const props = new Map<string, string>();
  let i = 0;

  while (i < attrs.length) {
    const name = /^[A-Za-z_][\w-]*/.exec(attrs.slice(i));
    if (name === null) {
      i += 1;
      continue;
    }

    i += name[0].length;
    if (attrs[i] !== '=') {
      props.set(name[0], 'true');
      continue;
    }

    i += 1;
    const from = i;
    if (attrs[i] === '"' || attrs[i] === "'") {
      i = attrs.indexOf(attrs[i] ?? '"', i + 1) + 1;
    } else if (attrs[i] === '{') {
      let depth = 0;
      let quote: string | null = null;
      for (; i < attrs.length; i += 1) {
        const ch = attrs[i];
        if (quote !== null) {
          if (ch === quote && attrs[i - 1] !== '\\') quote = null;
        } else if (ch === '"' || ch === "'" || ch === '`') quote = ch;
        else if (ch === '{') depth += 1;
        else if (ch === '}') {
          depth -= 1;
          if (depth === 0) {
            i += 1;
            break;
          }
        }
      }
    }
    props.set(name[0], attrs.slice(from, i));
  }

  return props;
}

/** A rule violation in one tag, in plain language; empty - clean. */
function violations(tag: Tag): string[] {
  const where = `${tag.file}:${tag.line} <${tag.component}>`;
  const found: string[] = [];
  const props = propsOf(tag.attrs);

  const size = props.get('size') ?? null;
  if (size !== null && !(AllowedSize[tag.component] ?? []).includes(size)) {
    found.push(`${where}: size=${size} поза шкалою (дозволено: без пропа, ${(AllowedSize[tag.component] ?? []).join(', ')})`);
  }

  for (const prop of ForbiddenProps) {
    if (props.has(prop)) found.push(`${where}: ручний проп «${prop}» — розмір задає шкала`);
  }

  const style = props.get('style') ?? null;
  if (style !== null && ForbiddenStyle.test(style)) {
    found.push(`${where}: style задає розмір/відступ/шрифт — розмір задає шкала`);
  }

  // U-5 (audit 2026-11): `variant="default"` ignores `color` (Mantine defaultVariantColorsResolver) - a destructive button
  // would be drawn neutral, like the "Cancel" next to it.
  if (tag.component === 'Button' && props.get('variant') === '"default"' && props.get('color') === '"statusError"') {
    found.push(`${where}: variant="default" гасить color="statusError" — руйнівна дія: variant="outline" (ui-conventions.md)`);
  }

  return found;
}

const AllTags = sourceFiles(SrcRoot).flatMap((file) => tagsOf(file, readFileSync(file, 'utf8')));

describe('правило кнопок: одна шкала розмірів', () => {
  it('сторож справді бачить кнопки застосунку (не порожній обхід)', () => {
    // ⚠ Zero tags would be green on any code. As of 2026-10-06 there are ~450.
    expect(AllTags.filter((tag) => tag.component === 'Button').length).toBeGreaterThan(300);
  });

  it('жодна кнопка, іконка-кнопка чи перемикач не виходить зі шкали', () => {
    expect(AllTags.flatMap(violations)).toEqual([]);
  });

  it.each([
    ['size="lg"', true],
    ['size="compact-xs"', true],
    ['size="sm"', true],
    ['h={40}', true],
    ['fz="md"', true],
    ['style={{ padding: 4 }}', true],
    ['styles={{ root: { height: 20 } }}', true],
    ['onClick={() => a > b} size="lg"', true],
    ['size="xs"', false],
    ['size="md"', false],
    ['style={{ flexShrink: 0 }}', false],
    ['variant="default" onClick={() => go({ px: 1 })}', false],
    ['leftSection={<Icon size={14} h={2} />} fullWidth', false],
    ['variant="default" color="statusError"', true],
    ['variant="outline" color="statusError"', false],
  ])('розбір тегу: %s → порушення %s', (attrs, bad) => {
    // ⛔ The parsing itself is part of the gate: without these lines "clean" could mean
    // "the regex did not read the tag to the end".
    const text = `<Button ${attrs}>Ok</Button>`;
    const [tag] = tagsOf('/x.tsx', text);
    expect(tag).toBeDefined();
    expect(violations(tag!).length > 0).toBe(bad);
  });
});

describe('шкала доходить до справжніх компонентів Mantine', () => {
  const ControlsCss = readFileSync(path.resolve(SrcRoot, 'shared/theme/controls.css'), 'utf8');
  const TokensCss = readFileSync(path.resolve(SrcRoot, 'shared/theme/tokens.css'), 'utf8');

  afterEach(() => {
    cleanup();
    for (const style of document.querySelectorAll('style[data-ecr-test-controls]')) style.remove();
  });

  function loadCss(): void {
    for (const css of [TokensCss, ControlsCss]) {
      const style = document.createElement('style');
      style.dataset['ecrTestControls'] = 'true';
      style.textContent = css;
      document.head.append(style);
    }
  }

  it('кнопка і перемикач типового розміру беруть висоту контролу (`--ecr-ctl-height`)', () => {
    loadCss();
    render(
      <MantineProvider theme={theme}>
        <Button>Export</Button>
        <SegmentedControl aria-label="format" data={['Excel', 'CSV']} />
      </MantineProvider>,
    );

    const button = screen.getByRole('button', { name: 'Export' });
    // ⚠ jsdom does not substitute `var()` (see `density.test.tsx`), so we check
    // two steps: the rule reached the REAL Mantine class and points to the same
    // variable as the input field, and the variable is the density number.
    expect(button.getAttribute('data-size')).toBe('sm');
    expect(getComputedStyle(button).getPropertyValue('--button-height-sm').trim()).toBe('var(--ecr-ctl-height)');
    expect(getComputedStyle(button).getPropertyValue('--button-height-xs').trim()).toBe('calc(24px * var(--ecr-fs, 1))');
    expect(getComputedStyle(document.documentElement).getPropertyValue('--ecr-ctl-height').trim()).toBe('28px');

    const label = document.querySelector('.mantine-SegmentedControl-label');
    expect(label).not.toBeNull();
    expect(getComputedStyle(label as Element).lineHeight).toBe('calc(var(--ecr-ctl-height) - 4px)');
  });

  it('`controls.css` підключено ПІСЛЯ стилів Mantine (інакше рівна специфічність програє)', () => {
    const main = readFileSync(path.resolve(SrcRoot, 'main.tsx'), 'utf8');
    const mantine = main.indexOf("import '@mantine/core/styles.css'");
    const controls = main.indexOf("import './shared/theme/controls.css'");

    expect(mantine).toBeGreaterThanOrEqual(0);
    expect(controls).toBeGreaterThan(mantine);
  });
});
