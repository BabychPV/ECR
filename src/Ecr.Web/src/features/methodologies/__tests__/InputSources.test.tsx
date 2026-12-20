import type { JSX } from 'react';
import { describe, expect, it } from 'vitest';
import { render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { collectorText, InputSourceCell, InputStreams, type MethodologyInputSources } from '../InputSources';

/**
 * ✎ all1217-pi-data-flow (PI-FLOW v2, human Q3): in "Read by the script" it is visible where the field comes from — PI (source · kind ·
 * owner › code ← attribute) or entered in the document; the calculation flows — with their entity.
 */
const Collector = {
  sourceId: 2,
  sourceCode: 'Flert_real',
  entityId: 7,
  entityKind: 'ElementTemplate',
  ownerCode: null,
  entityCode: 'FlareValve_EDV',
  sourceField: 'CalculatedFlow',
};

const Sources: MethodologyInputSources = {
  methodologyVersionId: 11,
  fields: [
    { fieldCode: 'Flow', collectedBy: [Collector] },
    { fieldCode: 'Manual', collectedBy: [] },
  ],
  streams: [
    { calcSubjectId: 3, code: 'FLARE_DAILY', sourceCode: 'Flert_real', source: Collector },
    { calcSubjectId: 4, code: 'OWN', sourceCode: 'FLERT', source: null },
  ],
};

function inMantine(node: JSX.Element) {
  return render(<MantineProvider>{node}</MantineProvider>);
}

describe('InputSources', () => {
  it('поле з PI показує джерело, сутність і атрибут; без збирача — «вводиться в документі»', () => {
    const flow = inMantine(<InputSourceCell fieldCode="flow" sources={Sources} />);
    expect(flow.container.querySelector('[data-input-source-kind="collected"]')?.textContent).toContain('CalculatedFlow');
    expect(collectorText(Collector)).toMatch(/^Flert_real · .*FlareValve_EDV ← CalculatedFlow$/);

    const manual = inMantine(<InputSourceCell fieldCode="Manual" sources={Sources} />);
    expect(manual.container.querySelector('[data-input-source-kind="document"]')).not.toBeNull();
    const unknown = inMantine(<InputSourceCell fieldCode="Other" sources={Sources} />);
    expect(unknown.container.querySelector('[data-input-source-kind="document"]')).not.toBeNull();
  });

  it('потоки методології — з сутністю чи власним запитом', () => {
    const view = inMantine(<InputStreams sources={Sources} />);
    expect(view.container.querySelectorAll('[data-input-stream]')).toHaveLength(2);
    expect(inMantine(<InputStreams sources={{ ...Sources, streams: [] }} />).container.querySelector('[data-testid="methodology-input-streams"]')).toBeNull();
  });
});
