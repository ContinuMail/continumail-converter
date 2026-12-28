// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import { formatBytes } from "./format";
import type { ProfileEntry } from "./types";

export const visibleProfiles = (entries: ProfileEntry[]): ProfileEntry[] => entries.filter((e) => e.convertible);
export const hiddenProfiles = (entries: ProfileEntry[]): ProfileEntry[] => entries.filter((e) => !e.convertible);

export function hiddenNote(entries: ProfileEntry[]): string | null {
  const hidden = hiddenProfiles(entries);
  if (hidden.length === 0) return null;
  if (hidden.length === 1) return `“${hidden[0].name}” was hidden — no convertible mail found in it.`;
  return `${hidden.length} profiles were hidden — no convertible mail found.`;
}

/** Account emails to show for a profile on the Source step — one chip each,
 * rather than collapsing to "first +N more". Falls back to the raw profile
 * name when no accounts resolved. */
export function profileAccountLabels(e: ProfileEntry): string[] {
  return e.accounts.length > 0 ? e.accounts : [e.name];
}

export const profileSubtext = (e: ProfileEntry): string => `${e.name} · ${e.path}`;

/** What tells an old profile from the one in use. */
export function profileFacts(e: ProfileEntry): string {
  const store = /[\\/]Packages[\\/][^\\/]*Thunderbird[^\\/]*[\\/]LocalCache[\\/]/i.test(e.path) ? "Microsoft Store version" : null;
  const inside = e.mailBytes == null ? null : e.mailBytes === 0 ? "No mail in this folder" : `${formatBytes(e.mailBytes)} of mail`;
  const size = !e.mailElsewhere ? inside : e.mailBytes ? `${inside}, and more in another folder` : "Mail is in another folder";
  const used = e.lastUsed == null ? null : `last used ${new Date(e.lastUsed).toLocaleDateString()}`;
  return [store, size, used].filter(Boolean).join(" · ");
}

/** Said when an address is in more than one profile, such as after a change to the version of the Microsoft Store. */
export function sharedAddressNote(entries: ProfileEntry[]): string | null {
  const all = visibleProfiles(entries).flatMap((e) => [...new Set(e.accounts.map((a) => a.toLowerCase()))]);
  return new Set(all).size === all.length ? null : "The same address is in more than one profile. Only the profile you select is converted, so no mail is doubled.";
}

/** Whether another profile has more mail and was used later. Then the default is probably an old one. */
const isOutdone = (e: ProfileEntry, all: ProfileEntry[]): boolean =>
  !e.mailElsewhere && all.some((o) => o !== e && (o.mailBytes ?? 0) > (e.mailBytes ?? Infinity) && (o.lastUsed ?? 0) > (e.lastUsed ?? 0));

/** Path to preselect, or null to change nothing. Never overrides an existing selection. */
export function pickDefaultProfile(entries: ProfileEntry[], currentProfileRoot: string | null): string | null {
  if (currentProfileRoot !== null) return null;
  const conv = visibleProfiles(entries);
  if (conv.length === 0) return null;
  if (conv.length === 1) return conv[0].path;
  // Two installations of Thunderbird can have a default each. An old one has less mail and was used before the other. Otherwise only the user knows.
  const defaults = conv.filter((e) => e.isDefault && !isOutdone(e, conv));
  return defaults.length === 1 ? defaults[0].path : null;
}
