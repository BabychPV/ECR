import { queryOptions, useQuery, useQueryClient } from '@tanstack/react-query';
import { useCallback, useMemo } from 'react';
import { describeCatalogue, findInCatalogue } from './api';
import {
  namedRegistries,
  namedStreams,
  withDescribed,
  type ScriptCatalogueEntry,
  type ScriptCatalogueGrain,
  type ScriptCatalogueKind,
  type ScriptCatalogueReason,
  type ScriptCatalogueTime,
} from './scriptCatalogue';
import { scriptKeys } from './scriptQueryKeys';
import type { CatalogueDescriptionDto, CatalogueItemDto } from './types';

/**
 * F400: the only place that knows the endpoint of the catalogue and turns its answer into the entries of the editor.
 *
 * ⛔ `use` is the text of the server or nothing: the editor never makes one up. A state or a value this client does not know means
 * "cannot be used" and a silent card, not a guess.
 */

/** Definitions change seldom, and the server keeps them for half a minute itself. */
const StaleMs = 60_000;

/** `describe` takes up to 50 addresses, a page of the list up to 500 things. */
const MaxAddresses = 50;
const PageSize = 500;

const Kinds: readonly ScriptCatalogueKind[] = ['table', 'registry', 'permit', 'permitTable', 'gas', 'pi', 'result'];
const Grains: readonly ScriptCatalogueGrain[] = [
  'tableRow', 'entry', 'permit', 'permitTableRow', 'gasFlow', 'gasVariant', 'gasComponent',
  'piEvent', 'piDay', 'piMonth', 'result', 'substanceResult',
];
const Times: readonly ScriptCatalogueTime[] = ['month', 'inForce', 'none'];
const Reasons: readonly ScriptCatalogueReason[] = ['noReader', 'codeNotSingle', 'noInput', 'eventEnd', 'newestOfAnyKey'];

function known<T extends string>(values: readonly T[], value: string | null): T | null {
  return values.find((candidate) => candidate === value) ?? null;
}

const Nothing: readonly ScriptCatalogueEntry[] = [];

/** `null` - a kind this client does not know. */
export function catalogueEntry(item: CatalogueItemDto, fields: CatalogueDescriptionDto['fields'] = []): ScriptCatalogueEntry | null {
  const kind = known(Kinds, item.kind);
  if (kind === null) return null;

  return {
    address: item.address,
    kind,
    code: item.code,
    names: { ...item.names },
    owner: item.ownerNames === null ? null : { ...item.ownerNames },
    grain: known(Grains, item.grain),
    time: known(Times, item.time),
    registryCode: item.registryCode,
    use: item.script.state === 'yes' ? item.script.insert : null,
    whyNot: known(Reasons, item.script.reason),
    // A script reads a column of a PI source by its name there, and nothing else of a PI calculation.
    fields: fields
      .filter((field) => kind !== 'pi' || field.role === 'input')
      .map((field) => ({
        code: kind === 'pi' ? (field.sourceName ?? field.code) : field.code,
        names: { ...field.names },
        dataType: field.dataType,
        unit: field.unitCode,
        isKey: field.isKey,
      })),
  };
}

async function readAll(): Promise<readonly ScriptCatalogueEntry[]> {
  const entries: ScriptCatalogueEntry[] = [];
  let cursor: string | null = null;
  do {
    const page = await findInCatalogue(cursor, PageSize);
    entries.push(...page.items.map((item) => catalogueEntry(item)).filter((entry) => entry !== null));
    cursor = page.nextCursor;
  } while (cursor !== null);
  return entries;
}

/** However many registries a script names, each one is described: in portions of what the server takes at once. */
async function describeAll(addresses: readonly string[]): ReturnType<typeof describeCatalogue> {
  const portions: string[][] = [];
  for (let from = 0; from < addresses.length; from += MaxAddresses) portions.push(addresses.slice(from, from + MaxAddresses));

  return (await Promise.all(portions.map((portion) => describeCatalogue(portion)))).flat();
}

const describedQuery = (addresses: readonly string[]) =>
  queryOptions({
    queryKey: scriptKeys.catalogueThings(addresses.join(' ')),
    queryFn: async () =>
      (await describeAll(addresses))
        .map((answer) => (answer.item === null ? null : catalogueEntry(answer.item, answer.fields)))
        .filter((entry) => entry !== null),
    staleTime: StaleMs,
  });

export interface ScriptCatalogue {
  readonly entries: readonly ScriptCatalogueEntry[];
  /** Fields of a thing; the thing as it is known already when they cannot be read. */
  readonly describe: (entry: ScriptCatalogueEntry) => Promise<ScriptCatalogueEntry>;
}

/** What the system has. Registries and PI calculations the script names come with their fields; of the rest they are asked for one by one, `describe`. */
export function useScriptCatalogue(text: string): ScriptCatalogue {
  const client = useQueryClient();
  const list = useQuery({ queryKey: scriptKeys.catalogue(), queryFn: readAll, staleTime: StaleMs });
  const all = list.data ?? Nothing;

  const named = namedRegistries(text).join('\n');
  const streams = namedStreams(text).join('\n');
  const addresses = useMemo(() => {
    const codes = new Set(named.split('\n'));
    const streamCodes = new Set(streams.split('\n'));
    return all
      .filter((entry) => (entry.registryCode !== null && codes.has(entry.registryCode)) || (entry.kind === 'pi' && streamCodes.has(entry.code)))
      .map((entry) => entry.address);
  }, [all, named, streams]);
  const described = useQuery({ ...describedQuery(addresses), enabled: addresses.length > 0 }).data;

  const describe = useCallback(
    async (entry: ScriptCatalogueEntry) => {
      if (entry.fields.length > 0) return entry;
      try {
        return (await client.fetchQuery(describedQuery([entry.address])))[0] ?? entry;
      } catch {
        return entry;
      }
    },
    [client],
  );

  const entries = useMemo(() => withDescribed(all, described ?? Nothing), [all, described]);
  return useMemo(() => ({ entries, describe }), [entries, describe]);
}
