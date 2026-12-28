// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import type { OptionsState } from "./options";
import type { Account, DiscoveredCalendar, DiscoveredAddressBook } from "./types";

export interface AlsoConvertInfo {
  appointments: { count: number; disabled: boolean };
  tasks: { count: number; disabled: boolean };
  contacts: { count: number; unknown: boolean; disabled: boolean };
}

/** Counts + per-type disable flags for the "Also convert" toggles.
 * Calendars and address books are kept as folders when they are empty, so events
 * and contacts disable only when there is no calendar or address book at all. */
export function alsoConvertInfo(
  calendars: DiscoveredCalendar[],
  addressBooks: DiscoveredAddressBook[],
): AlsoConvertInfo {
  const appt = calendars.reduce((n, c) => n + c.eventCount, 0);
  const task = calendars.reduce((n, c) => n + c.taskCount, 0);
  const known = addressBooks.filter((b) => b.contactCount != null);
  const contactCount = known.reduce((n, b) => n + (b.contactCount ?? 0), 0);
  const unknown = addressBooks.some((b) => b.contactCount == null);
  return {
    appointments: { count: appt, disabled: calendars.length === 0 },
    tasks: { count: task, disabled: task === 0 },
    contacts: { count: contactCount, unknown, disabled: addressBooks.length === 0 },
  };
}

/** What one calendar gives. An empty one is kept as an empty folder, like an empty mail folder. Thunderbird has one
 * list for events and tasks, so a calendar with only tasks needs no empty folder for events. */
export function calendarParts(c: DiscoveredCalendar, options: OptionsState, skipEmpty: boolean): { appointments: boolean; tasks: boolean } {
  const tasks = options.includeTasks && c.taskCount > 0;
  return { tasks, appointments: options.includeAppointments && (c.eventCount > 0 || (!skipEmpty && c.taskCount === 0)) };
}

/** A book that could not be counted may hold contacts, so it always stays. */
export function keepsBook(b: DiscoveredAddressBook, skipEmpty: boolean): boolean {
  return b.contactCount !== 0 || !skipEmpty;
}

/** Who leaves out an account leaves out its calendars and address books too. What belongs to no account always stays. */
export function ofSelectedAccounts<T extends { accountId: string | null; displayName: string }>(items: T[], accounts: Account[], selected: Set<string>): { kept: T[]; leftOut: string[] } {
  const isOut = (i: T) => i.accountId !== null && !selected.has(i.accountId) && accounts.some((a) => a.id === i.accountId);
  return { kept: items.filter((i) => !isOut(i)), leftOut: items.filter(isOut).map((i) => i.displayName) };
}
