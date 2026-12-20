import type { JSX } from 'react';
import { describe, it, expect } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { MappingPreview } from '@/api/types';
import { MappingGaps } from '@/features/mapping/MappingGaps';
import { MappingRows } from '@/features/mapping/MappingRows';

/**
 * Mapping view presentation (`ФВ-13.14`).
 *
 * ⛔ **Components** are tested, not the whole page. The reason is the same as
 * in `D1-12`: rendering the Mantine `Select` in jsdom takes minutes, and a page
 * test would have to be either disabled or given two minutes for every
 * case. The page as a whole stays under the a11y run, which already pays this
 * price once.
 *
 * ⚠ The string catalogue is not loaded here, so labels arrive as keys in
 * `⟦…⟧`. What is checked is the **data**: the tag path, the number, the column code — i.e. exactly
 * what the screen exists for.
 */
const Preview: MappingPreview = {
  sourceEntityId: 1,
  code: 'FLARE_01',
  displayName: 'Факел 01',
  fromUtc: '2026-09-01T00:00:00Z',
  toUtc: '2026-09-08T00:00:00Z',
  pointsSeen: 3,
  isTruncated: false,
  fields: [
    {
      fieldMapId: 1,
      sourceField: 'Flare_01_CO',
      outcome: 'Materialized',
      targetRowKey: 'Flare_01',
      targetColumnDefId: 100,
      targetColumnCode: 'CO_MASS',
      aggregation: 'Sum',
      sourceUnitCode: 'kg',
      targetUnitCode: 't',
      pointCount: 2,
      // ⚠ A string, as on the wire: `decimal` in responses travels as a string
      // (`e470777a`), so the fixture must be the same — otherwise it would verify
      // a shape the server no longer sends.
      foldedValue: '42.5',
      isActive: true,
      pendingSourceUnitChange: null,
    },
    {
      fieldMapId: 2,
      sourceField: 'Flare_1_CO',
      outcome: 'NoData',
      targetRowKey: 'Flare_01',
      targetColumnDefId: 101,
      targetColumnCode: 'CO_ALT',
      aggregation: 'Sum',
      sourceUnitCode: 'kg',
      targetUnitCode: 't',
      pointCount: 0,
      foldedValue: null,
      isActive: true,
      pendingSourceUnitChange: null,
    },
  ],
  rows: [
    {
      sourcePath: 'Flare_01_CO',
      timestamp: '2026-09-02T01:00:00Z',
      valueNumeric: '10',
      valueString: null,
      quality: 'Good',
      outcome: 'Materialized',
      targetRowKey: 'Flare_01',
      targetColumnCode: 'CO_MASS',
      aggregation: 'Sum',
    },
  ],
  unmappedSourceFields: [
    { sourcePath: 'Flare_01_NOx', pointCount: 7, lastSeenUtc: '2026-09-02T02:00:00Z' },
  ],
  uncoveredColumns: [
    {
      tableDefId: 50,
      columnDefId: 102,
      code: 'CH4_MASS',
      header: 'CH4 mass',
      isRequired: true,
      isUnfillable: true,
    },
  ],
};

/**
 * The same, plus a suspended mapping (`BE-27`) on a field that the server therefore
 * put into "goes nowhere": it counts addresses and gaps only for active ones.
 */
const WithPaused: MappingPreview = {
  ...Preview,
  fields: [
    ...Preview.fields,
    {
      fieldMapId: 3,
      sourceField: 'Flare_01_NOx',
      // ⚠ The "lands in the cell" state is deliberate: the server counts it for a
      // suspended one too, and that is exactly why the screen must not show it.
      outcome: 'Materialized',
      targetRowKey: 'Flare_01',
      targetColumnDefId: 103,
      targetColumnCode: 'NOX_MASS',
      aggregation: 'Sum',
      sourceUnitCode: 'kg',
      targetUnitCode: 't',
      pointCount: 7,
      foldedValue: '9.5',
      isActive: false,
      pendingSourceUnitChange: null,
    },
  ],
};

function show(node: JSX.Element): void {
  render(<MantineProvider>{node}</MantineProvider>);
}

describe('Перегляд мапінгу: реальні рядки', () => {
  it('показує рядок джерела разом із адресою, куди він лягає', () => {
    // ⛔ A verbatim requirement: the view ON REAL ROWS. Without an address next to it this
    // would be just a dump of points.
    show(<MappingRows preview={Preview} />);

    /*
     * ⛔ The address is searched WITHIN THE SAME row, not anywhere on screen:
     * the same text also appears in the mapping summary, so a search over the whole
     * document would stay green even if the address column were removed from the rows
     * entirely.
     *
     * ✎ 2026-09-19, A BEHAVIOUR CHANGE, not a locator tweak. Here stood
     * `getByText('2026-09-02T01:00:00Z')` — a search for the server's RAW string as
     * visible text. Since the label is drawn by `Timestamp` (`UI-07`), the screen shows
     * a readable form with seconds, while the raw string remained in `dateTime`.
     * The test assertion is unchanged — the source row is visible together with the address it
     * lands in; only the way to find that row changed, and the attribute
     * is tied to the value more precisely than a text match.
     */
    const cell = document.querySelector('time[datetime="2026-09-02T01:00:00Z"]');
    expect(cell, 'мітку рядка не намальовано елементом <time>').not.toBeNull();

    const row = cell?.closest('tr') ?? null;

    expect(row).not.toBeNull();
    expect(within(row!).getByText('Flare_01 · CO_MASS')).toBeDefined();
    expect(within(row!).getByText('10')).toBeDefined();
  });

  it('показує число, яке ляже в комірку, і обидві одиниці', () => {
    // ⚠ Both units: a mismatch between the source unit and the target one is
    // "the most frequent source of silent discrepancies in numbers" (`ФВ-16.9`).
    show(<MappingRows preview={Preview} />);

    expect(screen.getByText('42.5')).toBeDefined();
    expect(screen.getAllByText(/kg\s*→\s*t/).length).toBe(Preview.fields.length);
  });
});

describe('Перегляд мапінгу: призупинений мапінг', () => {
  function mapRow(sourceField: string): HTMLElement {
    const table = screen.getByText('⟦mapping.maps⟧').parentElement!.querySelector('table')!;
    const cell = within(table).getByText(sourceField);

    return cell.closest('tr')!;
  }

  it('призупинений мапінг позначено і без адреси', () => {
    show(<MappingRows preview={WithPaused} />);

    const row = mapRow('Flare_01_NOx');

    expect(within(row).getByText('⟦mapping.paused⟧')).toBeDefined();
    expect(row.getAttribute('data-mapping-state')).toBe('paused');
    // Muting by a token, not by a colour literal.
    expect(row.style.color).toBe('var(--ecr-muted)');
    // ⛔ It writes nothing anywhere: neither the address, nor the number "in the cell", nor the state.
    expect(screen.queryByText('Flare_01 · NOX_MASS')).toBeNull();
    expect(screen.queryByText('9.5')).toBeNull();
    expect(within(row).queryByText('⟦mapping.materialized⟧')).toBeNull();
    // What explains what has already been collected stays.
    expect(within(row).getByText('7')).toBeDefined();
  });

  it('діючий поруч лишається діючим: адреса і стан на місці', () => {
    show(<MappingRows preview={WithPaused} />);

    const row = mapRow('Flare_01_CO');

    expect(within(row).getByText('Flare_01 · CO_MASS')).toBeDefined();
    expect(within(row).queryByText('⟦mapping.paused⟧')).toBeNull();
    expect(row.hasAttribute('data-mapping-state')).toBe(false);
  });

  it('лічильник рахує діючі окремо від призупинених', () => {
    show(<MappingRows preview={WithPaused} />);

    expect(screen.getByTestId('mapping-counts').textContent).toBe(
      '⟦mapping.mapsSummary (active=2, paused=1)⟧',
    );
  });

  it('дзеркало: усі діючі — жодної позначки паузи й лічильника', () => {
    show(<MappingRows preview={Preview} />);

    expect(screen.queryByText('⟦mapping.paused⟧')).toBeNull();
    expect(document.querySelector('[data-mapping-state="paused"]')).toBeNull();
    expect(screen.queryByTestId('mapping-counts')).toBeNull();
  });

  it('на екрані поле лише з призупиненим мапінгом стоїть у «йде нікуди»', () => {
    show(<MappingGaps preview={WithPaused} />);

    const table = screen.getByText('⟦mapping.unmapped⟧').parentElement!.querySelector('table')!;

    expect(within(table).getByText('Flare_01_NOx')).toBeDefined();
  });

  it('призупинений без рядків розривом не значиться', () => {
    show(
      <MappingGaps
        preview={{
          ...Preview,
          fields: [
            Preview.fields[0]!,
            { ...Preview.fields[1]!, isActive: false },
          ],
          unmappedSourceFields: [],
          uncoveredColumns: [],
        }}
      />,
    );

    expect(screen.queryByText('Flare_1_CO')).toBeNull();
    expect(screen.getByText(/mapping\.noGaps/)).toBeDefined();
  });
});

describe('Перегляд мапінгу: розриви', () => {
  it('показує поле джерела, яке не лягає нікуди', () => {
    show(<MappingGaps preview={Preview} />);

    expect(screen.getByText('Flare_01_NOx')).toBeDefined();
    expect(screen.getByText('7')).toBeDefined();
  });

  it('показує мапінг, під який у джерелі немає жодного рядка', () => {
    // ⛔ The costliest gap: a typo in the AF path, which otherwise
    // is found a month later by an empty collection.
    show(<MappingGaps preview={Preview} />);

    expect(screen.getByText('Flare_1_CO')).toBeDefined();
  });

  it('показує колонку, за якою не стоїть нічого', () => {
    show(<MappingGaps preview={Preview} />);

    expect(screen.getByText('CH4_MASS')).toBeDefined();
  });

  it('без розривів каже про це прямо, а не мовчить', () => {
    // ⚠ `ФВ-14.22`: an empty list without words would read as "the check
    // did not run".
    show(
      <MappingGaps
        preview={{
          ...Preview,
          fields: [Preview.fields[0]!],
          unmappedSourceFields: [],
          uncoveredColumns: [],
        }}
      />,
    );

    expect(screen.getByText(/mapping\.noGaps/)).toBeDefined();
    expect(screen.queryByText('Flare_01_NOx')).toBeNull();
  });
});
