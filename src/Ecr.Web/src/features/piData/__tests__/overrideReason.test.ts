import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { overrideReasonText } from '../overrideReason';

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

  it('leaves the text of a person as it is', () => {
    expect(overrideReasonText('meter broken')).toBe('meter broken');
  });
});
