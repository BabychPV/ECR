import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import { AddSourceEntityModal } from '@/features/integration/AddSourceEntityModal';
import { sourceEntityKind, sourceEntityLabel } from '@/features/integration/sourceEntityKind';

/**
 * PI-FLOW-A (`D-597`): випадки колеги людини 09.12 на `PI_AIR` (`ECR_01_Air`) — AC-0 / AC-5.
 *
 * 1. «Назви самих атрибутів нічого не кажуть» — атрибут підписано `шаблон › елемент › атрибут`, корінь — шаблони.
 * 2. «при натисненні choose я маю листати в кінець» — «Вибрано» стоїть ПЕРЕД списком і показує атрибут, а не `0001`.
 * 3. Пошук вимкнено — тепер іде на сервер параметром `search`.
 * 4. «Event template» = `Name_En` — атрибут шаблоном подій не буває (`sourceEntityKind`).
 *
 * Мутаційні докази (2026-12-09, worktree, кожна окремо, відкат): М1 — панель «Вибрано» перенести під список → червоніє
 * «Вибрано угорі»; М2 — `search: ''` замість `search` у `CatalogLevel` → червоніє «пошук»; М3 — `isChoosable` повертає
 * `true` для атрибута шаблону → червоніє «атрибут шаблону — лише довідка»; М4 (2026-12-10, огляд #1092) — `entityPath:
 * item.path` замість `collectionPath(item.path)` → червоніє «елемент із навігаційним шляхом ?element=…».
 */

const Root = [
  { code: 'PermitMetaDataArea', displayName: 'PermitMetaDataArea', path: '?template=PermitMetaDataArea', kind: 'ElementTemplate', dataType: null, unitSymbol: null },
  { code: 'HSE_401_Air', displayName: 'HSE_401_Air', path: null, kind: 'EventTemplate', dataType: null, unitSymbol: null },
];

const Template = [
  { code: 'PermitMetaDataArea|Name_En', displayName: 'PermitMetaDataArea › Name_En', path: null, kind: 'TemplateAttribute', dataType: 'String', unitSymbol: null },
  { code: '0001', displayName: 'PermitMetaDataArea › 0001', path: '0001', kind: 'Element', dataType: 'Element', unitSymbol: null },
];

const Element = [
  { code: '0001|Name_En', displayName: 'PermitMetaDataArea › 0001 › Name_En', path: '0001|Name_En', kind: 'Attribute', dataType: 'String', unitSymbol: null },
  { code: '0001|Region', displayName: 'PermitMetaDataArea › 0001 › Region', path: '0001|Region', kind: 'Attribute', dataType: 'String', unitSymbol: null },
];

/** Вузол шаблону з ID елемента (огляд #1089): шлях елемента — навігаційний токен `?element=<GUID>`. */
const TemplateById = [
  { code: '0001', displayName: 'PermitMetaDataArea › 0001', path: '?element=6f1c2a9e-0000-4000-8000-000000000001', kind: 'Element', dataType: 'Element', unitSymbol: null },
];

let searches: string[] = [];
let posted: unknown[] = [];
let templateLevel: readonly (typeof Template)[number][] = Template;

function stub(): void {
  searches = [];
  posted = [];
  templateLevel = Template;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      if (init?.method === 'POST') {
        posted.push(JSON.parse(String(init.body)));
        return new Response(JSON.stringify({ id: 9 }), { status: 201, headers: { 'Content-Type': 'application/json' } });
      }

      const path = url.searchParams.get('path') ?? '';
      const search = url.searchParams.get('search') ?? '';
      searches.push(search);
      const level = path === '' ? Root : path.startsWith('?template=') ? templateLevel : Element;
      const items = level.filter((item) => item.displayName.toLowerCase().includes(search.toLowerCase()));

      return new Response(JSON.stringify({ items, nextCursor: null }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

async function row(dialog: HTMLElement, code: string): Promise<HTMLElement> {
  return waitFor(() => {
    const found = dialog.querySelector<HTMLElement>(`[data-catalog-item="${code}"]`);
    expect(found).not.toBeNull();
    return found as HTMLElement;
  });
}

describe('PI-FLOW-A: Add collection entity — випадки колеги людини', () => {
  it('шаблон → елемент → атрибут з власником; «Вибрано» угорі; POST з адресою елемент|атрибут', async () => {
    stub();
    renderWithQuery(<AddSourceEntityModal dataSourceId={2} sourceName="PI_AIR" opened onClose={() => undefined} />);

    const dialog = await screen.findByRole('dialog');

    // Корінь: шаблони, не голі атрибути.
    const template = await row(dialog, 'PermitMetaDataArea');
    expect(template.getAttribute('data-catalog-kind')).toBe('ElementTemplate');
    expect((await row(dialog, 'HSE_401_Air')).getAttribute('data-catalog-kind')).toBe('EventTemplate');
    fireEvent.click(within(template).getByRole('button', { name: /sources\.catalogOpenLevel/ }));

    // Атрибут шаблону — лише довідка: «Вибрати» немає (Q2: атрибут не ходить сам).
    const templateAttribute = await row(dialog, 'PermitMetaDataArea|Name_En');
    expect(within(templateAttribute).queryByRole('button', { name: /sources\.catalogChoose/ })).toBeNull();
    expect(within(templateAttribute).getByText(/piflow\.addTemplateFirst/)).toBeTruthy();

    fireEvent.click(within(await row(dialog, '0001')).getByRole('button', { name: /sources\.catalogOpenLevel/ }));
    const attribute = await row(dialog, '0001|Name_En');
    expect(within(attribute).getByText('PermitMetaDataArea › 0001 › Name_En')).toBeTruthy();
    fireEvent.click(within(attribute).getByRole('button', { name: /sources\.catalogChoose/ }));

    // «Вибрано» — перед списком у порядку документа, з атрибутом і шляхом, а не «0001».
    const chosen = dialog.querySelector<HTMLElement>('[data-entity-chosen]') as HTMLElement;
    await waitFor(() => expect(chosen.getAttribute('data-entity-chosen')).toBe('0001|Name_En'));
    expect(chosen.textContent).toContain('PermitMetaDataArea › 0001 › Name_En');
    expect(chosen.textContent).toContain('0001|Name_En');
    const level = dialog.querySelector('[data-catalog-level]') as HTMLElement;
    expect(chosen.compareDocumentPosition(level) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();

    fireEvent.click(within(dialog).getByRole('button', { name: /sources\.addEntity$|⟦sources\.addEntity⟧/ }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0]).toEqual({
      dataSourceId: 2,
      code: '0001|Name_En',
      displayName: 'PermitMetaDataArea › 0001 › Name_En',
      entityPath: '0001|Name_En',
      kind: 'Attribute',
      sourceKind: 'External',
      keyAttribute: null, // PI-FLOW-C2: ключ — лише для вʼюхи й шаблонів
    });
  });

  it('елемент із навігаційним шляхом ?element=… зберігається без entityPath — адреса збору його код (огляд #1092)', async () => {
    stub();
    templateLevel = TemplateById;
    renderWithQuery(<AddSourceEntityModal dataSourceId={2} sourceName="PI_AIR" opened onClose={() => undefined} />);

    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(await row(dialog, 'PermitMetaDataArea')).getByRole('button', { name: /sources\.catalogOpenLevel/ }));
    fireEvent.click(within(await row(dialog, '0001')).getByRole('button', { name: /sources\.catalogChoose/ }));

    const chosen = dialog.querySelector<HTMLElement>('[data-entity-chosen]') as HTMLElement;
    await waitFor(() => expect(chosen.getAttribute('data-entity-chosen')).toBe('0001'));
    // Токен з GUID людині не показується: це не адреса.
    expect(chosen.textContent).not.toContain('?element=');

    fireEvent.click(within(dialog).getByRole('button', { name: /sources\.addEntity$|⟦sources\.addEntity⟧/ }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0]).toMatchObject({ code: '0001', entityPath: null, kind: 'Element' });
  });

  it('пошук іде на сервер у межах відкритого рівня', async () => {
    stub();
    renderWithQuery(<AddSourceEntityModal dataSourceId={2} sourceName="PI_AIR" opened onClose={() => undefined} />);

    const dialog = await screen.findByRole('dialog');
    await row(dialog, 'PermitMetaDataArea');

    fireEvent.change(within(dialog).getByRole('textbox', { name: /piflow\.search/ }), { target: { value: 'HSE' } });

    await waitFor(() => expect(searches).toContain('HSE'));
    await waitFor(() => expect(dialog.querySelector('[data-catalog-item="PermitMetaDataArea"]')).toBeNull());
    expect(dialog.querySelector('[data-catalog-item="HSE_401_Air"]')).not.toBeNull();
  });

  it('вид і підпис збереженої сутності: Name_En колеги — атрибут елемента 0001, не шаблон подій', () => {
    const colleague = { code: '0001|Name_En', displayName: 'Name_En', entityPath: '0001', transport: 'PiSqlClient' };

    expect(sourceEntityKind(colleague)).toBe('Attribute');
    expect(sourceEntityLabel(colleague)).toBe('0001 › Name_En');
    expect(sourceEntityKind({ code: 'HSE_401_Air', displayName: 'HSE_401_Air', entityPath: null, transport: 'PiSqlClient' })).toBe(
      'EventTemplate',
    );
    expect(sourceEntityKind({ code: 'Plant', displayName: null, entityPath: '\\\\AF\\Plant', transport: 'PiWebApi' })).toBe('Element');
    expect(sourceEntityKind({ code: 'Q1', displayName: null, entityPath: null, transport: 'Sql' })).toBeNull();
  });
});
