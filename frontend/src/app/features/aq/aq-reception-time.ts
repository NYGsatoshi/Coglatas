const zonedTimestamp = /^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2})?)(\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$/;

export function formatReceptionTime(value: string | null | undefined, timeZone: string): string {
  if (!value) return '';
  const match = value.match(zonedTimestamp);
  const instant = new Date(value);
  if (!match || !Number.isFinite(instant.getTime())) return '';
  const fraction = match[2] ?? '';
  return formatInZone(instant, timeZone, fraction) || formatInZone(instant, 'UTC', fraction);
}

function formatInZone(instant: Date, timeZone: string, fraction: string): string {
  try {
    const parts = Object.fromEntries(new Intl.DateTimeFormat('en-CA', {
      timeZone, calendar: 'iso8601', numberingSystem: 'latn', hourCycle: 'h23',
      year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit',
      timeZoneName: 'longOffset',
    }).formatToParts(instant).map(part => [part.type, part.value]));
    const offset = parts['timeZoneName'].replace(/^GMT/, '').replace(/^[+-]00:00$/, '') || 'Z';
    return `${parts['year'].padStart(4, '0')}-${parts['month']}-${parts['day']}T${parts['hour']}:${parts['minute']}:${parts['second']}${fraction}${offset}`;
  } catch (error) {
    if (error instanceof RangeError) return '';
    throw error;
  }
}

export function receptionInstant(value: string, timeZone: string): bigint | null {
  const match = value.match(zonedTimestamp);
  const instant = new Date(value);
  const zone = /(?:Z|[+-]00:00)$/.test(value) ? 'UTC' : timeZone;
  if (!match || !Number.isFinite(instant.getTime()) || !formatInZone(instant, zone, match[2] ?? '').startsWith(match[1])) return null;
  const subMilliseconds = (match[2]?.slice(1) ?? '').padEnd(7, '0').slice(3);
  return BigInt(instant.getTime()) * 10_000n + BigInt(subMilliseconds);
}
