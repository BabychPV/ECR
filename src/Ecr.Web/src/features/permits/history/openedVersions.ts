import { useEffect, useRef } from 'react';
import { isStructureChanged } from '@/shared/polling/movingReads';

type Version = number | null | undefined;

/** What a request says about the version; without one the field is absent. */
export function shownVersion(version: Version): { templateVersionId?: number } {
  return version == null ? {} : { templateVersionId: version };
}

/**
 * F381: a window for permits or parts stays open while the page under it is read anew. It says the version its table (or the header) was of when
 * the window opened: the cell was chosen under those titles. ⛔ Only after the server has refused and the person has read why does their own
 * next press say the version shown now - as «save again» of the grid does.
 *
 * @param shown Version by table instance as the page shows it now; a table that is not loaded yet joins when it is.
 */
export function useOpenedVersions(shown: ReadonlyMap<number, Version>): {
  readonly of: (table: number) => { templateVersionId?: number };
  readonly onRefused: (error: unknown) => void;
} {
  const opened = useRef(new Map<number, number>());
  const told = useRef(false);
  useEffect(() => {
    for (const [table, version] of shown) if (version != null && !opened.current.has(table)) opened.current.set(table, version);
  });

  return {
    of: (table) => {
      // This press is of what is shown now, and only this version: a move after it is refused again.
      if (told.current) for (const [id, version] of shown) if (version != null) opened.current.set(id, version);
      told.current = false;

      return shownVersion(opened.current.get(table));
    },
    onRefused: (error) => {
      if (isStructureChanged(error)) told.current = true;
    },
  };
}
