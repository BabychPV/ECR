import { describe, expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import type { CellConflictDto } from '@/api/types';
import { renderWithMantine } from '@/test/render';
import { ConflictPanel } from '../ConflictPanel';

/**
 * doc-flow-ui-polish AC-1: in the conflict dialog the row is named in human language, not by the service key (GUID), the other's value
 * stands next to the author and time.
 *
 * ⛔ A row added by a user has a GUID key and no label (`label`): the grid gave the panel the key itself, and the person
 * read "32 hex characters" instead of "Row N".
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

  // ✎ fx-message-bar-covers-inspector: «Row» каже саме речення («Row {row}, column …») — інакше «Row Row 4».
  it('з відомим номером рядка — лише номер, автор і значення на місці', () => {
    show(() => 4);

    const text = screen.getByTestId('grid-conflict').textContent ?? '';
    expect(text).not.toContain(Guid);
    expect(text).toContain('row=4,');
    expect(text).not.toContain('grid.rowLabelHeader');
    expect(text).toContain('A. Serikbayev');
    expect(text).toContain('12.4');
  });
});
