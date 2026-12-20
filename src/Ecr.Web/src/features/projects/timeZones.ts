/**
 * The list of IANA time zones.
 *
 * ⛔ `supportedValuesOf('timeZone')` returns EXACTLY IANA identifiers
 * (`Asia/Atyrau`) — the server accepts no others (`ECR-CFG-4221`, directive ПК-1
 * №06 §3). There is deliberately no free input here: the zone is permanent (`ФВ-1.1a`), and
 * a typo in it would become a permanent property of the project.
 *
 * ⚠ `supportedValuesOf` is not available everywhere (and is absent in old environments). Without
 * a fallback the field would stay empty and the project would not be created: the server
 * rejects creation without a zone.
 */
export function timeZones(): string[] {
  const supported = (Intl as { supportedValuesOf?: (key: string) => string[] }).supportedValuesOf;
  const all = typeof supported === 'function' ? supported('timeZone') : [];

  // Atyrau first: the NCOC site (+05:00 without transitions, F-4).
  const fallback = ['Asia/Atyrau', 'Asia/Aqtau', 'Asia/Almaty', 'Asia/Oral', 'Europe/London', 'UTC'];

  return all.length > 0 ? all : fallback;
}
