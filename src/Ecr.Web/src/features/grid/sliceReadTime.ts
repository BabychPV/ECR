import type { TableSliceDto } from '@/api/types';

/**
 * When the read that brought a slice BEGAN (`Date.now()`): only a read that began after a month was recalculated surely has its new numbers.
 * The time of the answer says nothing: a read begun before may be answered after.
 *
 * Kept with the slice object itself, so it goes away with it.
 */
const startedAt = new WeakMap<TableSliceDto, number>();

/** Remembers when the read of the slice began; returns the slice. */
export function noteSliceRead(slice: TableSliceDto, at: number): TableSliceDto {
  startedAt.set(slice, at);
  return slice;
}

/** A changed copy of a slice in the cache (own edit, colour) is not a new read: it keeps the time of the original. */
export function keepSliceRead(original: TableSliceDto, copy: TableSliceDto): TableSliceDto {
  return noteSliceRead(copy, sliceReadAt(original));
}

/** When the read began; `0` - not known, that is, before anything. */
export function sliceReadAt(slice: TableSliceDto): number {
  return startedAt.get(slice) ?? 0;
}
