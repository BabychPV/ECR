import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { manualCellHint } from '@/features/grid/formulaOverride';
import { overrideReasonText, reasonToEdit } from '../overrideReason';

/** The constants of the server, read from its files: a changed word there must not come back to the screen in English only. */
function serverReason(file: string): string {
  const text = readFileSync(resolve(process.cwd(), '../Ecr.Application/Sources/CellBindings', file), 'utf8');
  return /const string ManualReason = "([^"]+)"/.exec(text)?.[1] ?? '';
}

describe('overrideReasonText', () => {
  it('says the reasons of the system by their keys', () => {
    expect(overrideReasonText(serverReason('CellBindingHandlers.cs'))).toContain('cellSource.reasonBeforeBinding');
    expect(overrideReasonText(serverReason('ConvertLegacyMapsHandler.cs'))).toContain('cellSource.reasonKeptOnConversion');
  });

  it('says them in the hint of a manual cell too, also a value brought by an Excel import', () => {
    const cell = { reason: serverReason('CellBindingHandlers.cs'), setBy: 'Admin', setAt: '2026-01-05T00:00:00Z' };
    expect(manualCellHint(cell as Parameters<typeof manualCellHint>[0])).toContain('cellSource.reasonBeforeBinding');
    expect(manualCellHint({ ...cell, reason: 'Excel import' } as Parameters<typeof manualCellHint>[0])).toContain('audit.reasonExcelImport');
  });

  it('leaves the text of a person as it is', () => {
    expect(overrideReasonText('meter broken')).toBe('meter broken');
  });

  it('gives only the text of a person to be changed: nobody saves the sentence of the system as their own', () => {
    expect(reasonToEdit(serverReason('CellBindingHandlers.cs'))).toBe('');
    expect(reasonToEdit(serverReason('ConvertLegacyMapsHandler.cs'))).toBe('');
    expect(reasonToEdit('meter broken')).toBe('meter broken');
  });
});
