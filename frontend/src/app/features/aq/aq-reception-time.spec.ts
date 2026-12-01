import { formatReceptionTime, receptionInstant } from './aq-reception-time';

describe('AQ reception timestamps', () => {
  const newYork = 'America/New_York';

  it('displays the event offset and distinguishes both occurrences in a daylight-saving overlap', () => {
    const earlier = formatReceptionTime('2026-11-01T05:30:00.123456Z', newYork);
    const later = formatReceptionTime('2026-11-01T06:30:00.123456Z', newYork);
    expect(earlier).toBe('2026-11-01T01:30:00.123456-04:00');
    expect(later).toBe('2026-11-01T01:30:00.123456-05:00');
    expect(receptionInstant(later, newYork)! - receptionInstant(earlier, newYork)!).toBe(36_000_000_000n);
  });

  it('rejects a nonexistent wall time, absent offset and normalized invalid date', () => {
    expect(receptionInstant('2026-03-08T02:30:00-05:00', newYork)).toBeNull();
    expect(receptionInstant('2026-11-01T01:30:00', newYork)).toBeNull();
    expect(receptionInstant('2026-02-31T10:30:00Z', 'UTC')).toBeNull();
  });

  it('keeps UTC instants editable when a stored time zone is unavailable in the browser', () => {
    const value = '2026-11-29T01:30:00Z';
    expect(formatReceptionTime(value, 'not/a-zone')).toBe(value);
    expect(receptionInstant(value, 'not/a-zone')).toBe(receptionInstant(value, 'UTC'));
  });
});
