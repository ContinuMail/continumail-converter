import { describe, it, expect } from "vitest";
import { alsoConvertInfo } from "./alsoConvert";
import type { DiscoveredCalendar, DiscoveredAddressBook } from "./types";

const cal = (eventCount: number, taskCount: number): DiscoveredCalendar => ({
  calId: "c", displayName: "d", storeKind: "local", storePath: "/s", calendarType: "both",
  isVisibleInThunderbird: true, eventCount, taskCount,
  defaultCalendarFolderPath: [], defaultTaskFolderPath: [], accountId: null,
});
const book = (contactCount: number | null): DiscoveredAddressBook =>
  ({ displayName: "b", path: `/b${contactCount}`, format: "thunderbird-sqlite", contactCount, accountId: null });

describe("alsoConvertInfo", () => {
  it("sums counts across calendars/books", () => {
    const i = alsoConvertInfo([cal(10, 2), cal(0, 5)], [book(4), book(3)]);
    expect(i.appointments.count).toBe(10);
    expect(i.tasks.count).toBe(7);
    expect(i.contacts.count).toBe(7);
  });
  it("offers calendars that are empty, because they are kept as folders", () => {
    const i = alsoConvertInfo([cal(0, 0)], []);
    expect(i.appointments.disabled).toBe(false);
    expect(i.tasks.disabled).toBe(true);
    expect(alsoConvertInfo([], []).appointments.disabled).toBe(true);
  });
  it("keeps contacts enabled when a count is unknown", () => {
    const i = alsoConvertInfo([], [book(null)]);
    expect(i.contacts.disabled).toBe(false);
    expect(i.contacts.unknown).toBe(true);
    expect(i.contacts.count).toBe(0);
  });
  it("disables contacts only when there are no books", () => {
    expect(alsoConvertInfo([], []).contacts.disabled).toBe(true);
    expect(alsoConvertInfo([], [book(0), book(0)]).contacts.disabled).toBe(false);
    expect(alsoConvertInfo([], [book(0), book(null)]).contacts.disabled).toBe(false);
  });
});
