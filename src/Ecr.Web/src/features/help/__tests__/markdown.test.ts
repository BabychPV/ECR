import { describe, expect, it } from 'vitest';
import {
  documentTitle,
  headingAnchor,
  isAdminAudience,
  parseInline,
  parseMarkdown,
  withoutHiddenLinks,
  type Block,
} from '../markdown';
import { helpLanguage, isHelpAdmin } from '../helpLanguage';
import type { CurrentUserDto } from '@/api/types';

describe('headingAnchor — якір із номера розділу, однаковий для всіх мов', () => {
  it.each([
    ['4.13. Экспорт в Excel', 's4-13'],
    ['A3.2. Разрешения', 'sa3-2'],
    ['1. Вход и безопасность', 's1'],
    ['4.1. Экранда не бар', 's4-1'],
  ])('%s → %s', (text, anchor) => {
    expect(headingAnchor(text)).toBe(anchor);
  });

  it('заголовок без номера якоря не має', () => {
    expect(headingAnchor('Частые вопросы')).toBeUndefined();
  });
});

describe('parseMarkdown', () => {
  const source = [
    '<!-- audience: all -->',
    '# 4. Работа в документе',
    '',
    'Текст **жирный** и `код`,',
    'продолжение абзаца.',
    '',
    '![Экран документа](img/user/document.webp)',
    '',
    '## 4.1. Что на экране',
    '',
    '1. Первый',
    '   - вложенный',
    '2. Второй',
    '',
    '| Файл | Для кого |',
    '|---|---|',
    '| `01-vhod.md` | все |',
  ].join('\n');
  const blocks = parseMarkdown(source);

  it('коментар audience не потрапляє в текст, заголовки отримують якорі', () => {
    expect(blocks[0]).toMatchObject({ kind: 'heading', level: 1, id: 's4', text: '4. Работа в документе' });
    expect(blocks.find((b) => b.kind === 'heading' && b.level === 2)).toMatchObject({ id: 's4-1' });
    expect(documentTitle(blocks)).toBe('4. Работа в документе');
  });

  it('рядки абзацу склеюються, жирний і код розпізнано', () => {
    const paragraph = blocks.find((b) => b.kind === 'paragraph');
    expect(paragraph).toEqual({
      kind: 'paragraph',
      inline: [
        { kind: 'text', text: 'Текст ' },
        { kind: 'strong', children: [{ kind: 'text', text: 'жирный' }] },
        { kind: 'text', text: ' и ' },
        { kind: 'code', text: 'код' },
        { kind: 'text', text: ', продолжение абзаца.' },
      ],
    });
  });

  it('окремий рядок-зображення — фігура', () => {
    expect(blocks).toContainEqual({ kind: 'figure', alt: 'Экран документа', src: 'img/user/document.webp' });
  });

  it('вкладений список лишається вкладеним', () => {
    const list = blocks.find((b) => b.kind === 'list');
    expect(list).toMatchObject({ ordered: true, items: [{ children: [{ ordered: false, items: [{}] }] }, {}] });
  });

  it('таблиця: шапка й рядки', () => {
    const table = blocks.find((b) => b.kind === 'table');
    expect(table).toMatchObject({ header: [[{ text: 'Файл' }], [{ text: 'Для кого' }]], rows: [[[{ kind: 'code', text: '01-vhod.md' }], [{ text: 'все' }]]] });
  });

  it('посилання з вкладеним текстом', () => {
    expect(parseInline('См. [раздел 4](04-dokument.md#s4-2).')).toEqual([
      { kind: 'text', text: 'См. ' },
      { kind: 'link', href: '04-dokument.md#s4-2', children: [{ kind: 'text', text: 'раздел 4' }] },
      { kind: 'text', text: '.' },
    ]);
  });
});

describe('приховування адмін-розділів', () => {
  it('isAdminAudience — лише перший рядок `<!-- audience: admin -->`', () => {
    expect(isAdminAudience('<!-- audience: admin -->\n# A1.')).toBe(true);
    expect(isAdminAudience('﻿<!-- audience: admin -->\n# A1.')).toBe(true);
    expect(isAdminAudience('<!-- audience: all -->\n# 1.')).toBe(false);
    expect(isAdminAudience('# 1.\n<!-- audience: admin -->')).toBe(false);
  });

  it('пункти змісту на приховані розділи зникають разом з підписом порожнього списку', () => {
    const blocks = parseMarkdown(
      ['Для всех:', '', '- [Вход](01-vhod.md)', '', 'Только для администраторов:', '', '- [A1](a01-proekty-i-kampaniya.md)', '- [A2](a02-shablony.md)'].join('\n'),
    );
    const hidden = (href: string): boolean => href.startsWith('a0');
    const kept: Block[] = withoutHiddenLinks(blocks, hidden);
    expect(kept.map((b) => b.kind)).toEqual(['paragraph', 'list']);
    expect(JSON.stringify(kept)).not.toContain('администраторов');
    expect(withoutHiddenLinks(blocks, () => false)).toHaveLength(4);
  });

  const me = (permissions: string[]): CurrentUserDto => ({ permissions }) as unknown as CurrentUserDto;

  it('адмін — за правами керування; права перегляду довідників адміном не роблять', () => {
    expect(isHelpAdmin(me(['Security.ManageRoles']))).toBe(true);
    expect(isHelpAdmin(me(['System.ViewHealth']))).toBe(true);
    expect(isHelpAdmin(me(['Template.View', 'Registry.View', 'Calculation.View']))).toBe(false);
    expect(isHelpAdmin(undefined)).toBe(false);
  });
});

describe('helpLanguage — мова інтерфейсу, інакше en', () => {
  it.each([
    ['ru', 'ru'],
    ['en', 'en'],
    ['kz', 'kz'],
    ['kk', 'kz'],
    ['uk', 'en'],
    [undefined, 'en'],
  ])('%s → %s', (ui, help) => {
    expect(helpLanguage(ui)).toBe(help);
  });
});
