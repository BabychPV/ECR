import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { Timestamp } from '@/shared/ui/Timestamp';
import { formatDate, formatDateTime } from '@/shared/format';

/**
 * `D15-09`, step `UI-07`: a point in time is readable on screen and exact in the markup.
 *
 * ⛔ Why the suite looks this way. The temptation is to check the verbatim string
 * («Sep 19, 2026, 6:51 PM»). That would be a test NOT of the product but of the current language
 * of the suite and the ICU version in Node: it would turn red from a Node upgrade without breaking
 * anything. So the expected value is taken from the same `shared/format`, and a separate
 * assertion proves that the result DIFFERS from the raw input — otherwise
 * the equality would stay green even on a component that formats nothing.
 */

function show(node: React.ReactElement): void {
  render(node);
}

const Moment = '2026-09-19T18:51:58.275Z';

describe('Timestamp: видиме читабельне, точне — в розмітці', () => {
  it('показує момент мовою набору, а не сирий ISO', () => {
    show(<Timestamp value={Moment} />);

    const node = screen.getByText(formatDateTime(Moment));

    // ⛔ The main assertion: the visible text does NOT equal what came in.
    expect(node.textContent).not.toBe(Moment);
    expect(node.textContent).not.toMatch(/T\d{2}:\d{2}/);
  });

  it('точне значення лишається в розмітці — доказ не втрачено', () => {
    /*
     * ⛔ This is the half because of which the argument «the audit log needs the raw
     * ISO» stops being an argument AGAINST formatting: the value has not gone anywhere,
     * it is in `dateTime` and in `title`.
     */
    show(<Timestamp value={Moment} />);

    const node = document.querySelector('time');

    expect(node?.getAttribute('datetime')).toBe(Moment);
    expect(node?.getAttribute('title')).toBe(Moment);
  });

  it('dateOnly не вигадує години', () => {
    show(<Timestamp value="2026-01-01" dateOnly />);

    const node = screen.getByText(formatDate('2026-01-01'));

    expect(node.textContent).not.toMatch(/\d{1,2}:\d{2}/);
  });

  it('календарна дата не зʼїжджає на добу', () => {
    /*
     * ⛔ A measured trap, not a hypothesis: the specification says `new Date('2026-01-01')`
     * must be read as UTC, and with a negative offset this gives the previous day
     * (`Intl(en, America/New_York)` → «Dec 31, 2025»). What is checked here is
     * the consequence visible in ANY zone: a parsed calendar date is
     * LOCAL midnight, i.e. exactly the same day and hour zero.
     */
    show(<Timestamp value="2026-01-01" />);

    const node = document.querySelector('time');
    const shown = node?.textContent ?? '';

    expect(shown).toContain(formatDate('2026-01-01'));
    expect(shown, 'календарну дату розібрано як UTC — година «поїхала»').toBe(
      formatDateTime(new Date(2026, 0, 1)),
    );
  });

  it('precise додає секунди, і саме цим відрізняється від дефолту', () => {
    /*
     * ⛔ The default is deliberately WITHOUT seconds: excess precision on screen is read as
     * importance and makes one scrutinize a number that has no meaning. `precise`
     * exists for one specific case — telemetry labels in the mapping
     * view, where adjacent measurements differ by exactly a second.
     *
     * ⚠ Both assertions are mandatory: the first — that seconds ARE there, the second — that without
     * the flag they are NOT. Without the second the check would stay green if
     * `precise` stopped affecting anything.
     */
    show(<Timestamp value={Moment} precise />);

    const precise = document.querySelector('time')?.textContent ?? '';

    expect(precise).toMatch(/\d{1,2}:\d{2}:\d{2}/);
    expect(precise).not.toBe(formatDateTime(Moment));
  });

  it('немає моменту — видима позначка, а не порожня комірка', () => {
    show(<Timestamp value={null} />);

    // ⚠ An empty cell is read two ways («none» or «failed to load») —
    // the same was already caught on `DocumentsPage` (UI-walkthrough F6).
    expect(screen.getByText('—')).toBeDefined();
    expect(document.querySelector('time')).toBeNull();
  });

  it('зіпсоване значення показується як є, а не ховається за тире', () => {
    /*
     * ⛔ Otherwise a corrupted server value would look exactly like
     * a missing one, and a data defect would be read as an empty cell.
     */
    show(<Timestamp value="не дата" />);

    expect(screen.getByText('не дата')).toBeDefined();
    expect(screen.queryByText('—')).toBeNull();
    expect(document.querySelector('time')).toBeNull();
  });
});
