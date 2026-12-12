import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import type { SourceEntityStatus } from '@/api/types';
import { AddSourceEntityModal } from '@/features/integration/AddSourceEntityModal';
import { sourceEntityKind } from '@/features/integration/sourceEntityKind';

/**
 * PI-FLOW ui2 (`D-597`): вид іде в тілі POST; атрибут шаблону — лише за наявної сутності-шаблону; маркер «показано
 * перші N» — рядок без кнопок; вид збереженої сутності береться з API.
 *
 * Мутаційні докази (2026-12-09, відкат): М1 — прибрати `kind: catalogKind(item)` з тіла POST → червоніє «вид іде в тілі»;
 * М2 — `hasOwner` завжди `true` → червоніє «атрибут шаблону без сутності-шаблону».
 * ✎ PI-FLOW-C2 (2026-12-10, відкат): М3 — прибрати `keyAttribute` з тіла POST → червоніє «вʼюху можна завести»;
 * М4 — поле ключа для будь-якого виду (без `KEYED_KINDS.has`) → червоніє «атрибут шаблону — поля ключа немає».
 */
const Root = [
  { code: 'Tpl', displayName: 'Tpl', path: '?template=Tpl', kind: 'ElementTemplate', dataType: null, unitSymbol: null },
  { code: 'Tpl|Name', displayName: 'Tpl › Name', path: null, kind: 'TemplateAttribute', dataType: 'String', unitSymbol: null },
  { code: 'View1', displayName: 'View1', path: null, kind: 'TemplateView', dataType: null, unitSymbol: null },
  { code: '?truncated', displayName: '50', path: null, kind: 'Truncated', dataType: null, unitSymbol: null },
];

let posted: Record<string, unknown>[] = [];

function stub(): void {
  posted = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'POST') {
        posted.push(JSON.parse(String(init.body)) as Record<string, unknown>);
        return new Response(JSON.stringify({ id: 9 }), { status: 201, headers: { 'Content-Type': 'application/json' } });
      }

      return new Response(JSON.stringify({ items: Root, nextCursor: null }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

function template(code: string): SourceEntityStatus {
  return { code, kind: 'ElementTemplate', dataSourceId: 2, id: 5 } as unknown as SourceEntityStatus;
}

async function open(existing: readonly SourceEntityStatus[]): Promise<HTMLElement> {
  stub();
  renderWithQuery(
    <AddSourceEntityModal dataSourceId={2} sourceName="PI" opened onClose={() => undefined} existing={existing} />,
  );
  const dialog = await screen.findByRole('dialog');
  await waitFor(() => expect(dialog.querySelector('[data-catalog-item="Tpl"]')).not.toBeNull());

  return dialog;
}

describe('PI-FLOW ui2: Add collection entity', () => {
  it('вид іде в тілі POST: шаблон елементів можна завести', async () => {
    const dialog = await open([]);
    const row = dialog.querySelector('[data-catalog-item="Tpl"]') as HTMLElement;

    fireEvent.click(within(row).getByRole('button', { name: /sources\.catalogChoose/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /sources\.addEntity$|⟦sources\.addEntity⟧/ }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0]?.['kind']).toBe('ElementTemplate');
    expect(posted[0]?.['code']).toBe('Tpl');
  });

  it('атрибут шаблону без сутності-шаблону: «Choose» немає, є примітка', async () => {
    const dialog = await open([]);
    const row = dialog.querySelector('[data-catalog-item="Tpl|Name"]') as HTMLElement;

    expect(within(row).queryByRole('button', { name: /sources\.catalogChoose/ })).toBeNull();
    expect(row.querySelector('[data-catalog-needs-template]')).not.toBeNull();
    expect(row.textContent).toContain('piflow.addTemplateFirst');
  });

  it('атрибут шаблону з сутністю-шаблоном: «Choose» є, kind=TemplateAttribute у тілі', async () => {
    const dialog = await open([template('Tpl')]);
    const row = dialog.querySelector('[data-catalog-item="Tpl|Name"]') as HTMLElement;

    fireEvent.click(within(row).getByRole('button', { name: /sources\.catalogChoose/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /sources\.addEntity$|⟦sources\.addEntity⟧/ }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0]?.['kind']).toBe('TemplateAttribute');
  });

  it('маркер «показано перші N» — рядок без кнопок і без вибору', async () => {
    const dialog = await open([]);
    const marker = dialog.querySelector('[data-catalog-truncated]') as HTMLElement;

    expect(marker).not.toBeNull();
    expect(marker.textContent).toContain('piflow.truncated');
    expect(marker.querySelector('button')).toBeNull();
    expect(dialog.querySelector('[data-catalog-item="?truncated"]')).toBeNull();
  });

  it('C2: вʼюху можна завести; атрибут ключа іде в тілі POST обрізаним', async () => {
    const dialog = await open([]);
    const row = dialog.querySelector('[data-catalog-item="View1"]') as HTMLElement;

    fireEvent.click(within(row).getByRole('button', { name: /sources\.catalogChoose/ }));
    const key = dialog.querySelector('[data-key-attribute]') as HTMLInputElement;
    expect(key).not.toBeNull();
    fireEvent.change(key, { target: { value: ' IssueId ' } });
    fireEvent.click(within(dialog).getByRole('button', { name: /sources\.addEntity$|⟦sources\.addEntity⟧/ }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0]).toMatchObject({ kind: 'TemplateView', code: 'View1', keyAttribute: 'IssueId' });
  });

  it('C2: без ключа — null; для атрибута поля ключа немає', async () => {
    const dialog = await open([template('Tpl')]);

    fireEvent.click(within(dialog.querySelector('[data-catalog-item="Tpl"]') as HTMLElement).getByRole('button', { name: /sources\.catalogChoose/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: /sources\.addEntity$|⟦sources\.addEntity⟧/ }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0]?.['keyAttribute']).toBeNull();
  });

  it('C2: атрибут шаблону — поля ключа немає', async () => {
    const dialog = await open([template('Tpl')]);

    fireEvent.click(within(dialog.querySelector('[data-catalog-item="Tpl|Name"]') as HTMLElement).getByRole('button', { name: /sources\.catalogChoose/ }));
    expect(dialog.querySelector('[data-key-attribute]')).toBeNull();
  });

  it('вид збереженої сутності береться з API; Unclassified — власний вид; запасний вивід лише без kind', () => {
    const old = { code: '0001|Name_En', displayName: null, entityPath: null, transport: 'PiSqlClient' } as const;

    expect(sourceEntityKind({ ...old, kind: 'Unclassified' })).toBe('Unclassified');
    expect(sourceEntityKind({ ...old, kind: 'TemplateAttribute' })).toBe('TemplateAttribute');
    expect(sourceEntityKind(old)).toBe('Attribute');
  });
});
