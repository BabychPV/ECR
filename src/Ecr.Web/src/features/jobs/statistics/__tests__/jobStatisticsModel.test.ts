import { describe, expect, it } from 'vitest';
import {
  anchorOf,
  anchorParam,
  changePercent,
  durationText,
  findingsOf,
  groupByOf,
  heatRows,
  journalSearchOf,
  periodKindOf,
  periodWindow,
  shiftAnchor,
  signedPercent,
} from '../jobStatisticsModel';
import { group, totals, weekStatistics } from './jobStatisticsFixtures';

/**
 * Model of the "Statistics" tab: calendar periods in local time, conclusions with thresholds, "day × hour" map.
 *
 * ⚠ Dates are built by the local-time constructor — the test does not depend on the machine time zone.
 */
const day = (date: Date): string => anchorParam(date);

describe('період — календарний', () => {
  it('тиждень починається з понеділка, а неділя належить тижню, що закінчується', () => {
    // 06.12.2026 — a Sunday.
    const window = periodWindow('week', new Date(2026, 11, 6, 15, 30));

    expect(day(window.from)).toBe('2026-11-30');
    expect(day(window.to)).toBe('2026-12-07');
    expect(day(window.compareFrom)).toBe('2026-11-23');
  });

  it('місяць порівнюється з попереднім місяцем іншої довжини, а не з «30 днів тому»', () => {
    const window = periodWindow('month', new Date(2026, 2, 31));

    expect(day(window.from)).toBe('2026-03-01');
    expect(day(window.to)).toBe('2026-04-01');
    expect(day(window.compareFrom)).toBe('2026-02-01');
  });

  it('доба — від місцевої півночі до наступної', () => {
    const window = periodWindow('day', new Date(2026, 11, 8, 23, 59));

    expect(window.from.getTime()).toBe(new Date(2026, 11, 8).getTime());
    expect(window.to.getTime()).toBe(new Date(2026, 11, 9).getTime());
    expect(window.compareFrom.getTime()).toBe(new Date(2026, 11, 7).getTime());
  });

  it('стрілки зсувають на цілий період, через межу року теж', () => {
    expect(day(shiftAnchor('month', new Date(2026, 0, 15), -1))).toBe('2025-12-01');
    expect(day(shiftAnchor('week', new Date(2026, 11, 8), 1))).toBe('2026-12-14');
    expect(day(shiftAnchor('day', new Date(2026, 11, 1), -1))).toBe('2026-11-30');
  });

  it('якір з адреси: негодящий рядок — сьогодні; невідомий період чи групування — типові', () => {
    const now = new Date(2026, 11, 8, 12);

    expect(day(anchorOf('2026-11-03', now))).toBe('2026-11-03');
    expect(anchorOf('03.11.2026', now)).toBe(now);
    expect(anchorOf(null, now)).toBe(now);
    expect(periodKindOf('year')).toBe('week');
    expect(periodKindOf('month')).toBe('month');
    expect(groupByOf('nope')).toBe('type');
    expect(groupByOf('author')).toBe('author');
  });
});

describe('числа', () => {
  it('зміна у відсотках: без бази — немає з чим порівнювати', () => {
    expect(changePercent(150, 100)).toBe(50);
    expect(changePercent(80, 100)).toBe(-20);
    expect(changePercent(10, 0)).toBeNull();
    expect(changePercent(10, null)).toBeNull();
    expect(signedPercent(22)).toBe('+22%');
    expect(signedPercent(-8)).toBe('−8%');
    expect(signedPercent(0)).toBe('0%');
  });

  it('тривалість обирає одиницю за величиною', () => {
    expect(durationText(400)).toBe('⟦jobStats.durUnderSecond⟧');
    expect(durationText(18_000)).toBe('⟦jobStats.durSeconds (s=18)⟧');
    expect(durationText(250_000)).toBe('⟦jobStats.durMinutes (m=4, s=10)⟧');
    expect(durationText(3 * 3_600_000 + 47 * 60_000)).toBe('⟦jobStats.durHours (h=3, m=47)⟧');
  });
});

describe('висновки', () => {
  it('повний набір: сповільнення, очікування в черзі, час на провали', () => {
    const findings = findingsOf(weekStatistics());

    expect(findings.map((finding) => finding.kind)).toEqual(['slower', 'waited', 'failedTime']);
    const slower = findings[0];
    expect(slower?.kind === 'slower' && slower.group.key).toBe('recalc:document');
    expect(slower?.kind === 'slower' && slower.ratio).toBe(2);
    const waited = findings[1];
    expect(waited?.kind === 'waited' && waited.hours).toBe(1);
  });

  it('один довгий запуск — не тренд: замало запусків у будь-якому з періодів', () => {
    const quiet = { totals: totals(), hours: [] };

    expect(findingsOf(weekStatistics({ ...quiet, groups: [group({ runs: 4, p95Ms: 90_000, previousRuns: 20, previousP95Ms: 10_000 })] }))).toEqual([]);
    expect(findingsOf(weekStatistics({ ...quiet, groups: [group({ runs: 20, p95Ms: 90_000, previousRuns: 4, previousP95Ms: 10_000 })] }))).toEqual([]);
  });

  it('пороги: +20% і приріст менший за секунду — шум', () => {
    const quiet = { totals: totals(), hours: [] };

    expect(findingsOf(weekStatistics({ ...quiet, groups: [group({ p95Ms: 48_000, previousP95Ms: 40_000 })] }))).toEqual([]);
    expect(findingsOf(weekStatistics({ ...quiet, groups: [group({ p95Ms: 900, previousP95Ms: 300 })] }))).toEqual([]);
  });

  it('з кількох сповільнень показано найбільше', () => {
    const stats = weekStatistics({
      totals: totals(),
      hours: [],
      groups: [group({ key: 'a', p95Ms: 60_000, previousP95Ms: 40_000 }), group({ key: 'b', p95Ms: 120_000, previousP95Ms: 30_000 })],
    });
    const [finding] = findingsOf(stats);

    expect(finding?.kind === 'slower' && finding.group.key).toBe('b');
  });

  it('спокійний період — висновків немає', () => {
    expect(findingsOf(weekStatistics({ totals: totals(), hours: [], groups: [group()] }))).toEqual([]);
  });
});

describe('карта «день × година»', () => {
  it('повна сітка періоду; години лягають у місцевий день і годину; рівень — частка від піку', () => {
    const stats = weekStatistics();
    const rows = heatRows(stats.hours, periodWindow('week', new Date(2026, 11, 2)));

    expect(rows).toHaveLength(7);
    expect(rows.every((row) => row.cells.length === 24)).toBe(true);
    expect(day(rows[0]?.day ?? new Date(0))).toBe('2026-11-30');

    const tuesday = rows[1]?.cells[10];
    expect(tuesday).toMatchObject({ hour: 10, busyMs: 1_800_000, runs: 20, maxWaitMs: 180_000, level: 1 });
    expect(rows[3]?.cells[14]?.level).toBeCloseTo(1 / 3, 5);
    expect(rows[0]?.cells[0]).toMatchObject({ busyMs: 0, runs: 0, level: 0 });
  });

  it('порожній період — сітка є, рівні нульові', () => {
    const rows = heatRows([], periodWindow('day', new Date(2026, 11, 2)));

    expect(rows).toHaveLength(1);
    expect(rows[0]?.cells.every((cell) => cell.level === 0)).toBe(true);
  });
});

describe('рядок групи веде в журнал', () => {
  it('фільтр журналу відповідає групуванню; група без ознаки — без посилання', () => {
    expect(journalSearchOf(group(), 'type')).toBe('?type=Ecr.Application.Ports.IExcelExportJob');
    expect(journalSearchOf(group({ projectId: 7 }), 'project')).toBe('?project=7');
    expect(journalSearchOf(group({ documentKey: 'DOC-42' }), 'document')).toBe('?q=DOC-42');
    expect(journalSearchOf(group({ userDisplayName: 'D. Akhmetova' }), 'author')).toBe('?q=D.+Akhmetova');
    expect(journalSearchOf(group({ projectId: null }), 'project')).toBeNull();
    expect(journalSearchOf(group({ userDisplayName: null }), 'author')).toBeNull();
  });
});
