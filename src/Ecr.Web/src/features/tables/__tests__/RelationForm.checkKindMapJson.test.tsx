import { useState, type JSX } from 'react';
import { describe, it, expect } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { RelationForm } from '../RelationForm';
import { emptyDraft, type RelationDraft } from '../relation';
import { testTheme } from '@/test/render';

/**
 * Audit pass 8, lane7, item 12: the table relation form showed «Column mapping»
 * fully active for EVERY `Kind`, including `Check`, whose own
 * label (`tables.kindCheck` — «a cross-table rule, no values move») directly
 * says nothing is to be transferred. The fix is deliberately narrow — `Check` only: for
 * the other five kinds (Mirror/Rollup/Reference/Cascade/Copy) no domain source
 * documents which field is not applicable to them (`Kind` there
 * is purely descriptive today).
 *
 * ⛔ The string catalog is not loaded (as in `editor.test.tsx` nearby) —
 * labels arrive as keys in `⟦…⟧`; the structure is checked (disabled,
 * description change), not the translation.
 */
function Harness(): JSX.Element {
  const [draft, setDraft] = useState<RelationDraft>(emptyDraft());

  return (
    <RelationForm
      draft={draft}
      tables={[]}
      disabled={false}
      saving={false}
      onChange={setDraft}
      onSubmit={() => {}}
    />
  );
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <Harness />
    </MantineProvider>,
  );
}

describe('RelationForm: «Column mapping» для Kind=Check (аудит-пас 8, lane7, п.12)', () => {
  it('Kind=Rollup (початковий) — «Column mapping» активне', () => {
    show();

    const mapJson = screen.getByLabelText('⟦tables.mapJson⟧') as HTMLTextAreaElement;
    expect(mapJson.hasAttribute('disabled')).toBe(false);
    expect(screen.getByText('⟦tables.mapJsonHint⟧')).toBeDefined();
  });

  it('Kind=Check: «Column mapping» АКТИВНЕ (D-230: MapJson left/right обов\'язковий) і має власну підказку', () => {
    show();

    fireEvent.change(screen.getByLabelText('⟦tables.relationKind⟧'), {
      target: { value: 'Check' },
    });

    const mapJson = screen.getByLabelText('⟦tables.mapJson⟧') as HTMLTextAreaElement;
    // ⛔ Mutation proof: with `disabled={disabled || isCheck}` a relation of kind Check
    // cannot be created from the web form — the server without `MapJson` gives `mapMissingField`.
    expect(mapJson.hasAttribute('disabled')).toBe(false);
    expect(screen.getByText('⟦tables.mapJsonCheckHint⟧')).toBeDefined();
    expect(screen.queryByText('⟦tables.mapJsonHint⟧')).toBeNull();

    fireEvent.change(mapJson, { target: { value: '{"left":"A","right":"B"}' } });
    expect(mapJson.value).toBe('{"left":"A","right":"B"}');
  });

  it('перемикання назад із Check на інший Kind знову вмикає поле', () => {
    show();

    const kindSelect = screen.getByLabelText('⟦tables.relationKind⟧');
    fireEvent.change(kindSelect, { target: { value: 'Check' } });
    fireEvent.change(kindSelect, { target: { value: 'Mirror' } });

    const mapJson = screen.getByLabelText('⟦tables.mapJson⟧') as HTMLTextAreaElement;
    expect(mapJson.hasAttribute('disabled')).toBe(false);
    expect(screen.getByText('⟦tables.mapJsonHint⟧')).toBeDefined();
  });
});
