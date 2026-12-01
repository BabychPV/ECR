import { describe, expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import type { CellConflictDto } from '@/api/types';
import { renderWithMantine } from '@/test/render';
import { ConflictPanel } from '../ConflictPanel';

/**
 * doc-flow-ui-polish AC-1: у діалозі конфлікту рядок названо людською мовою, а не службовим ключем (GUID), чуже значення
 * стоїть поруч із автором і часом.
 *
 * ⛔ Рядок, доданий користувачем, має ключ-GUID, а підпису (`label`) не має: сітка віддавала панелі сам ключ, і людина
 * читала «32 символи hex» замість «Row N».
 */

const Guid = '3f2a9c1b7d4e48a6b5c0d1e2f3a4b5c6';

const conflict: CellConflictDto = {
  rowKey: Guid,
  columnCode: 'C2',
  yourValue: 9,
  theirValue: 12.4,
  theirUser: 'A. Serikbayev',
  theirOrigin: 'UserEdit',
  theirChangedAt: '2026-02-01T09:15:00.0000000Z',
  currentVersion: '0xFF',
};

function show(rowOrdinal?: (rowKey: string) => number | null): void {
  renderWithMantine(
    <ConflictPanel
      conflict={{ conflicts: [conflict], more: 0 }}
      rowLabel={(rowKey) => rowKey}
      {...(rowOrdinal === undefined ? {} : { rowOrdinal })}
      columnHeader={(code) => code}
      busy={false}
      onKeepMine={() => undefined}
      onDiscardMine={() => undefined}
    />,
  );
}

describe('ConflictPanel: рядок без підпису не показує GUID (AC-1)', () => {
  it('службовий ключ не потрапляє в текст', () => {
    show();

    expect(screen.getByTestId('grid-conflict').textContent ?? '').not.toContain(Guid);
  });

  it('з відомим номером рядка — «Row N», автор і значення на місці', () => {
    show(() => 4);

    const text = screen.getByTestId('grid-conflict').textContent ?? '';
    expect(text).not.toContain(Guid);
    expect(text).toContain('⟦grid.rowLabelHeader⟧ 4');
    expect(text).toContain('A. Serikbayev');
    expect(text).toContain('12.4');
  });
});
