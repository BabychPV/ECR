/**
 * Zone name for a person (✎ P-1124-4): `Asia/Atyrau` → «Atyrau», `America/Argentina/Buenos_Aires` → «Buenos Aires».
 * Not a translation — the same name from the zone database, only without the region and underscores.
 */
export function zoneCityName(zone: string): string {
  const city = zone.slice(zone.lastIndexOf('/') + 1).replace(/_/g, ' ');
  return city === '' ? zone : city;
}
