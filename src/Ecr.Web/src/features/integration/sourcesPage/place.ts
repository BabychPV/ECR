/** Addresses inside `/admin/sources`. They are relative, so the links work wherever the page stands. */

/** A link to the page without anything chosen: "All connections". */
export const AllHref = '?';
export const TrashHref = '?view=trash';

/** `?panel=<code>` is the old address of a connection: links to it are in letters and bookmarks. */
export const connectionHref = (code: string): string => `?panel=${encodeURIComponent(code)}`;

export const itemHref = (id: number): string => `?entity=${String(id)}`;

/** Prefix of the run drawer in `?panel=`: a run and a connection code share this parameter. */
export const RunPanelPrefix = 'run:';

/**
 * What the tabs below the header keep in the address. Another tab starts with none of it: a filter of one list means nothing for the next.
 */
export const ListParams: Readonly<Record<string, null>> = {
  show: null,
  q: null,
  writes: null,
  schedule: null,
  columns: null,
  dataSource: null,
  item: null,
  state: null,
  from: null,
  to: null,
  coverageStatus: null,
};

/** The connection of the address; while a run is open in `?panel=`, the connection is in `?connection=`. */
export function connectionOf(params: URLSearchParams): string | null {
  const panel = params.get('panel');

  return panel === null || panel.startsWith(RunPanelPrefix) ? params.get('connection') : panel;
}

/**
 * The tab an address without `?tab=` means. Addresses kept from before the tabs (a run, a filter of the log, a reason of "not applied")
 * open the list they are about.
 */
export function impliedTab(params: URLSearchParams): 'runs' | 'notApplied' | null {
  if (params.get('panel')?.startsWith(RunPanelPrefix) === true) return 'runs';
  if (['dataSource', 'item', 'state', 'from', 'to'].some((name) => params.has(name))) return 'runs';

  return params.has('coverageStatus') ? 'notApplied' : null;
}
