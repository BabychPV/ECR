import { describe, expect, it } from 'vitest';
import { connectionTabs } from '../connectionPageModel';

/** The tabs of a connection by rights (F294). */
describe('connectionTabs', () => {
  it('all rights: what is read first, the connection itself last', () => {
    expect(connectionTabs({ canView: true, canSchedule: true })).toEqual(['entities', 'runs', 'notApplied', 'schedule', 'events', 'connection']);
  });

  it('without Integration.Manage no items and no events; without EditSchedule no schedule', () => {
    expect(connectionTabs({ canView: false, canSchedule: false })).toEqual(['connection', 'runs', 'notApplied']);
    expect(connectionTabs({ canView: false, canSchedule: true })).toEqual(['connection', 'runs', 'notApplied', 'schedule']);
    expect(connectionTabs({ canView: true, canSchedule: false })).toEqual(['entities', 'runs', 'notApplied', 'events', 'connection']);
  });
});
