import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';

import { expect, test } from '@playwright/test';

/** Throwaway: tools/perf/user-load.ps1 for real, 5 users, against the one-off database of this stand. */
test('userLoadTool: refuses while a source is on, then runs 5 users', () => {
  test.setTimeout(600_000);
  const root = path.resolve(process.cwd(), '..', '..');
  const server = process.env['ECR_E2E_SQL_SERVER'] ?? '';
  const database = process.env['ECR_E2E_SQL_DATABASE'] ?? '';
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  const out = mkdtempSync(path.join(os.tmpdir(), 'user-load-'));
  const users = path.join(out, 'users.csv');
  writeFileSync(users, 'userName,password\ne2e-admin,E2E-Adm1n-Work-2026!\n');
  const sql = (q: string) => execFileSync('sqlcmd', ['-S', server, '-U', login, '-C', '-b', '-I', '-d', database, '-Q', q], { encoding: 'utf8' });
  const run = () => {
    const r = spawnSync('pwsh', ['-NoProfile', '-File', path.join(root, 'tools', 'perf', 'user-load.ps1'), '-Server', server, '-Database', database, '-ConfirmCopy',
      '-SqlLogin', login, '-UsersCsv', users, '-PeriodKey', process.env['ECR_E2E_PERIOD'] ?? '', '-AppDll', path.join(root, 'src/Ecr.Api/bin/Debug/net10.0/Ecr.Api.dll'),
      '-QueueMode', 'Quartz', '-Users', '5', '-Sessions', '5', '-DurationSeconds', '60', '-RampSeconds', '5', '-AllowFewerTargets', '-GuardCpuPercent', '101', '-OutDir', out],
    { encoding: 'utf8', timeout: 480_000 });
    // eslint-disable-next-line no-control-regex
    const text = `${r.stdout}\n${r.stderr}`.replace(/\u001b\[[0-9;]*m/g, '');
    console.log(`exit ${String(r.status)}\n${text}`);
    return { code: r.status, text };
  };

  sql("IF NOT EXISTS (SELECT 1 FROM ext.DataSource WHERE IsActive = 1) THROW 50000, 'the stand has no active source: nothing to refuse', 1;");
  const refused = run();
  expect(refused.code).toBe(1);
  expect(refused.text).toContain('can still reach real sources or people');

  // The switch of every kind on at least one row, then the tool twice: it can be repeated.
  sql('UPDATE sec.[User] SET ReceivesAlerts = 1;');
  const harmless = (...more: string[]) => execFileSync('pwsh', ['-NoProfile', '-File', path.join(root, 'tools', 'copy-harmless.ps1'), '-Server', server, '-Database', database, '-SqlLogin', login, ...more], { encoding: 'utf8' });
  const first = harmless();
  console.log(first);
  expect(first).toMatch(/ext\.DataSource: [1-9]/);
  expect(first).toMatch(/sec\.\[User\]: [1-9]/);
  expect(harmless()).not.toMatch(/: [1-9]\d* switched off/);
  harmless('-Check');
  const done = run();
  expect([0, 2], 'finished: within the budget or over it').toContain(done.code);
  for (const step of ['list', 'open', 'issues-year', 'patch']) expect(done.text).toMatch(new RegExp(`\\| ${step} \\| [1-9]\\d* \\| [1-9]`));
});
