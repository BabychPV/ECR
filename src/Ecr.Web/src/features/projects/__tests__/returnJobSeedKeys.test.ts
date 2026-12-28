import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/** H14: every text of a return that runs as a job is in the seed in three languages, with the parameters the server and the page give. */
const seed = readSeedSql();
const Marker = '-- PROJECTS:return-job ── ';

function rows(lang: 'en' | 'ru' | 'kz'): Map<string, string> {
  const begin = seed.indexOf(Marker);
  const end = seed.indexOf(Marker, begin + Marker.length);
  expect(begin).toBeGreaterThan(0);
  expect(end).toBeGreaterThan(begin);

  const out = new Map<string, string>();
  for (const match of seed.slice(begin, end).matchAll(new RegExp(`\\(N'([^']+)', N'${lang}', N'((?:[^']|'')*)'`, 'g'))) {
    out.set(match[1] ?? '', match[2] ?? '');
  }
  return out;
}

const placeholders = (text: string | undefined): string => [...(text ?? '').matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');

describe('texts of a return from the archive that runs as a job', () => {
  it('are there in en, ru and kz with the same parameters', () => {
    const [en, ru, kz] = [rows('en'), rows('ru'), rows('kz')];

    expect(Object.fromEntries([...en].map(([key, text]) => [key, placeholders(text)]))).toEqual({
      'jobs.kind.unarchiveProject': '',
      'jobs.unarchiveChecking': '',
      'jobs.unarchiveMarking': 'done,total',
      'projects.lifecycle.notReadAgain': '',
      'projects.unarchiveReturn.started': '',
      'projects.unarchiveReturn.running': '',
      'projects.unarchiveReturn.runningHint': '',
      'projects.unarchiveReturn.runningReason': '',
      'projects.unarchiveReturn.failed': 'error',
      'projects.unarchiveReturn.stopped': '',
      'projects.unarchiveReturn.stop': '',
      'projects.unarchiveReturn.stopping': '',
      'projects.unarchiveReturn.stopTitle': 'code',
      'projects.unarchiveReturn.stopText': '',
      'err.ECR-AUTH-0403.unarchiveStarterLostRight': '',
      'err.ECR-PRD-0409.unarchiveRunning': '',
      'err.ECR-JOB-0409.unarchiveStoppedBefore': '',
    });
    for (const other of [ru, kz]) {
      expect([...other.keys()].sort()).toEqual([...en.keys()].sort());
      expect([...en].filter(([key, text]) => placeholders(other.get(key)) !== placeholders(text))).toEqual([]);
    }
  });

  it('send nobody to "My tasks" to stop it: there is no such button there', () => {
    for (const texts of [rows('en'), rows('ru'), rows('kz')]) {
      expect([...texts.values()].filter((text) => /My tasks|Моих задачах|Менің тапсырмаларым/.test(text))).toEqual([]);
    }
  });
});
