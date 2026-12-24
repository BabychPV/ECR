#!/usr/bin/env node
// Перебалансування шардів e2e за виміряними тривалостями (план: src/Ecr.Web/e2e/shard-plan.json).
//
// Навіщо. Шард 1 = «усе, що не заявив інший шард», тож кожен новий spec-файл їде в шард 1, і той росте:
// 02.11 ~24 хв тестів → розклали → 08.12 знову 49 хв проти ~10 хв у решти. Повний e2e триває стільки,
// скільки найдовший шард, тому час прогону ріс разом із кількістю тестів (40 → 62 хв).
//
// Що робить. Бере тривалості тестів із журналів шардів ЗЕЛЕНОГО повного прогону e2e-stand (репортер list)
// і переносить файли із шарда 1 у найлегший із шардів 2..M, найважчі першими. Чинні заявки шардів 2..M
// не чіпає (сусіди тестів змінюються якнайменше). У шарді 1 лишаються файли з `pinnedToShard1` плану та все,
// чого не було в прогоні, - він навмисно найлегший: це запас під нові файли.
//
// A file of `splittable` in the plan is moved test by test (`file::regex` claims): a file as heavy as half a part would only make another
// part the longest one. List a file there only when its tests need nothing from each other. A new test of it goes to part 1.
//
// Використання (потрібен `gh` з доступом до репозиторію):
//   node tools/e2e-shard-rebalance.mjs <run-id>            - показати розклад «було / стане»
//   node tools/e2e-shard-rebalance.mjs <run-id> --write    - і переписати план
//   ... --newer <run-id>   - a targeted run (`grep`) of specs changed since: their times replace those of the full run
//
// Коли запускати: шард 1 у повному прогоні помітно довший за решту (тривалість шардів - у переліку jobs).

import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const args = process.argv.slice(2);
const at = args.indexOf('--newer');
const newer = at < 0 ? null : args.splice(at, 2)[1] ?? '';
const [run, flag] = args;
if (!/^\d+$/.test(run ?? '') || (flag && flag !== '--write') || args.length > 2 || (newer !== null && !/^\d+$/.test(newer))) {
  console.error('Використання: node tools/e2e-shard-rebalance.mjs <run-id> [--write] [--newer <run-id>]');
  process.exit(2);
}

const repo = process.env.GITHUB_REPOSITORY ?? 'BabychPV/ECR';
const gh = (...args) => execFileSync('gh', args, { encoding: 'utf8', maxBuffer: 1 << 28 });

const planPath = join(dirname(fileURLToPath(import.meta.url)), '..', 'src', 'Ecr.Web', 'e2e', 'shard-plan.json');
const planText = readFileSync(planPath, 'utf8');
const plan = JSON.parse(planText);
const shards = Object.keys(plan.claims).map(Number).sort((a, b) => a - b);
const pinned = new Set(plan.pinnedToShard1 ?? []);
const splittable = new Set(plan.splittable ?? []);
/**
 * The claim of one test: `tools/e2e-stand.ps1` puts what follows `::` into a regular expression over the whole title, where the names of the
 * groups are joined by a space. A repeated test is the same test.
 */
const claimOf = (file, title) => `${file}::${title.replace(/ \(retry #\d+\)$/, '').replaceAll(' › ', ' ').replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?: |$)`;

// Рядок репортера list: «✓  12 [chromium] › e2e/file.spec.ts:10:3 › назва (1.2s)».
const row = /[✓✘]\s+\d+ \[chromium\] › e2e[\\/]([^:]+):\d+:\d+ › (.*) \(([0-9.]+)(ms|s|m)\)\s*$/u;
const seconds = { ms: 0.001, s: 1, m: 60 };
/** shard -> file (of a splittable file: the claim of the test) -> seconds of a green run. */
function timesOf(id) {
  const result = new Map();
  for (const job of JSON.parse(gh('api', `repos/${repo}/actions/runs/${id}/jobs?per_page=100`)).jobs) {
    const shard = Number(/shard (\d+)\//.exec(job.name)?.[1]);
    if (!shard) continue;
    if (job.conclusion !== 'success') {
      console.error(`Шард ${shard} прогону ${id} не зелений (${job.conclusion}) - тривалості ненадійні.`);
      process.exit(1);
    }
    const files = new Map();
    const log = gh('api', `repos/${repo}/actions/jobs/${job.id}/logs`, '--allow-escape-sequences');
    for (const line of log.split('\n')) {
      const hit = row.exec(line.replace(/\x1b\[[0-9;]*m/g, '').trimEnd());
      if (!hit) continue;
      const unit = splittable.has(hit[1]) ? claimOf(hit[1], hit[2]) : hit[1];
      files.set(unit, (files.get(unit) ?? 0) + Number(hit[3]) * seconds[hit[4]]);
    }
    result.set(shard, files);
  }
  return result;
}

const byShard = timesOf(run);
for (const [file, sec] of newer === null ? [] : [...timesOf(newer).values()].flatMap((files) => [...files])) {
  const holders = [...byShard.values()].filter((files) => files.has(file));
  // A file that is split between parts keeps its measured shares.
  if (holders.length === 1) holders[0].set(file, sec);
}
if (byShard.size !== shards.length + 1 || !byShard.has(1)) {
  console.error(`У прогоні ${run} шардів ${byShard.size}, а план описує ${shards.length + 1}: потрібен ПОВНИЙ прогін на цьому плані.`);
  process.exit(1);
}

const sum = (files) => [...files.values()].reduce((a, b) => a + b, 0);
const load = new Map(shards.map((k) => [k, sum(byShard.get(k))]));
const before = [sum(byShard.get(1)), ...shards.map((k) => load.get(k))];

// Файл, поділений між шардами за назвами тестів (`файл::регекс`), у шарді 1 лишається своєю рештою.
const split = new Set(shards.flatMap((k) => plan.claims[k]).filter((e) => e.includes('::')).map((e) => e.split('::')[0]).filter((file) => !splittable.has(file)));
const movable = [...byShard.get(1)].filter(([file]) => !pinned.has(file) && !split.has(file)).sort((a, b) => b[1] - a[1]);
let rest = before[0];
const moved = [];
for (const [file, sec] of movable) {
  const lightest = shards.reduce((a, b) => (load.get(a) <= load.get(b) ? a : b));
  // Шард 1 лишаємо на чверть легшим за найлегшого сусіда: нові файли їдуть саме в нього.
  if (rest <= load.get(lightest) * 0.75) break;
  plan.claims[lightest].push(file);
  load.set(lightest, load.get(lightest) + sec);
  rest -= sec;
  moved.push(file);
}

const min = (s) => (s / 60).toFixed(1);
console.log(`Тести за шардами, хв (без підйому стенда), прогін ${run}:`);
console.log(`  було:  ${before.map(min).join(' / ')}`);
console.log(`  стане: ${[rest, ...shards.map((k) => load.get(k))].map(min).join(' / ')}`);
console.log(`  перенесено файлів: ${moved.length}; у шарді 1 лишається ${byShard.get(1).size - moved.length}`);

if (flag === '--write') {
  const eol = planText.includes('\r\n') ? '\r\n' : '\n';
  writeFileSync(planPath, (JSON.stringify(plan, null, 2) + '\n').replace(/\n/g, eol));
  console.log(`Записано ${planPath}`);
}
