// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import type { IssueCount, UnavailableMail } from "./outcome";

export interface ScanTotals {
  messages: number;
  bytes: number;
  sourceBytes: number;
  sources: number;
}

export interface SourceRow {
  id: string;
  path: string;
  displayName: string;
  messages: number;
  bytes: number;
  sourceBytes: number;
  dateFrom: string | null;
  dateTo: string | null;
  warnings: number;
  skipped: number;
  /** How the mail is stored. See isReadable in folderState.ts. */
  type?: string;
  /** Only from a profile or a folder tree. */
  state?: FolderState;
  listedMessages?: number | null;
  /** Left behind by an account that was removed from Thunderbird, without any mail on this computer. */
  removedAccount?: boolean;
  /** For a link that leads nowhere. */
  place?: string | null;
  /** The scan could not read it, so its numbers say nothing. */
  failed?: boolean;
  /** When it was written last, before the scan read it. */
  modified?: string | null;
  /** How many of the messages were deleted in Thunderbird and are still in the file. */
  deleted?: number;
}

/** Why a folder or an account shows the mail that it shows. Only "empty" means that there is none. */
export type FolderState =
  | "ok" | "empty" | "index-only" | "not-opened" | "not-read" | "moved" | "delivers-elsewhere" | "unreadable" | "unsupported" | "no-folder"
  /** Only from the scan: it has data, and no mail was found in it. */
  | "no-mail";

export interface AccountNote {
  state: FolderState;
  name: string;
  accountId: string | null;
  place: string | null;
  /** For moved mail. "read": it is in the list, and the note is about the old folder. */
  result?: "read" | "not-found" | "unreadable" | null;
}

export interface SourceConfigEntry {
  path: string;
  type: string;
  targetFolder?: string;
  targetFolderPath?: string[];
  msfPath?: string;
  /** What the scan saw, so that the run can tell when it has changed since. */
  scanned?: { bytes: number; modified: string | null; messages: number; deleted?: number };
}

export interface CalendarSourceConfigTS {
  storePath: string;
  calId: string;
  includeAppointments: boolean;
  includeTasks: boolean;
  appointmentFolderPath?: string[];
  taskFolderPath?: string[];
}

export interface ContactSourceConfigTS {
  path: string;
  format: string;
  targetFolderPath?: string[];
}

export interface OutputGroupConfig {
  name: string;
  maxSizeMB?: number;
  folderMapping: "mirror" | "flatten";
  includeEmptyFolders: boolean;
  sources: SourceConfigEntry[];
  calendars?: CalendarSourceConfigTS[];
  contacts?: ContactSourceConfigTS[];
}

export interface ConversionConfig {
  outputs: OutputGroupConfig[];
  profilePath?: string;
  junkHandling?: "Off" | "Category" | "Folder";
  dropExpunged?: boolean;
  keepOriginals?: boolean;
  includeSavedSearches?: boolean;
  includeToDoBar?: boolean;
  includeAllCategories?: boolean;
  detachedFilesFolder?: string;
}

export interface FileStat {
  path: string;
  size: number;
}

export interface EnrichmentSummary {
  matched: number;
  skippedMissingId: number;
  skippedDuplicateId: number;
  noMsfMatch: number;
  expungedMatched: number;
  expungedDropped: number;
  sourcesAttempted: number;
  sourcesEnriched: number;
  sourcesDegraded: number;
}

export type Versioned = { schemaVersion?: number };

/** Terminal events carry these. `readOutcome` checks them. */
export interface OutcomeFields {
  outcome?: string;
  issues?: IssueCount[];
  partial?: string | null;
  partials?: string[];
  acceptablePartials?: string[];
  unavailable?: UnavailableMail;
  conversionErrors?: number;
  leftovers?: string[];
}

export type ConvertEvent = (
  | { type: "started"; input?: string; outputDirectory?: string; deletedMail?: "included" | "excluded" }
  | { type: "scan"; totalMessages: number }
  | {
      type: "progress";
      converted: number;
      total: number;
      warnings: number;
      skipped: number;
      bytes: number;
      currentSource?: string | null;
      currentFolder?: string | null;
      phase?: string;
      appointmentsConverted?: number; appointmentsTotal?: number;
      tasksConverted?: number; tasksTotal?: number;
      contactsConverted?: number; contactsTotal?: number;
    }
  | { type: "warning"; source: string; identifier: string; reason: string }
  | {
      type: "done" | "incomplete";
      converted: number;
      skipped: number;
      warnings: number;
      outputs: string[];
      outputDirectory?: string;
      report?: string;
      elapsedMs: number;
      enrichment?: EnrichmentSummary;
      appointmentsConverted?: number; appointmentsSkipped?: number; appointmentWarnings?: number;
      tasksConverted?: number; tasksSkipped?: number; taskWarnings?: number;
      contactsConverted?: number; contactsSkipped?: number; contactWarnings?: number;
    }
  | { type: "error"; stage?: string; message: string; fatal: boolean; outputs?: string[]; unverifiedOutputs?: string[] }
  | {
      type: "cancelled";
      deleted: string[];
      outputs: string[];
      converted: number;
      skipped: number;
      warnings: number;
      elapsedMs?: number;
    }
) & Versioned & OutcomeFields;

export type AddressResolution = "identity" | "server" | "local-folders" | "not-found";

export interface Account {
  id: string;
  folderSegment: string;
  accountPath: string;
  store: string | null;
  email: string | null;
  host: string | null;
  addressResolution: AddressResolution;
}

export interface DiscoveredSource {
  path: string;
  type: string;
  targetFolderPath: string[];
  displayName: string;
  sourceBytes: number;
  msfPath: string | null;
  accountId: string | null;
  state?: FolderState;
  listedMessages?: number | null;
  /** Left behind by an account that was removed from Thunderbird, without any mail on this computer. */
  removedAccount?: boolean;
  place?: string | null;
}

export interface DiscoverWarning {
  code: string;
  path: string;
  targetFolderPath: string[] | null;
  segment: string | null;
  segmentIndex: number | null;
  relatedPaths: string[] | null;
  message: string;
}

export interface DiscoverSkipped {
  code: string;
  path: string;
  reason: string;
}

export interface DiscoverPairing {
  pairedMsfCount: number;
  unpairedMboxCount: number;
  orphanMsfCount: number;
}

export interface DiscoveredCalendar {
  calId: string;
  displayName: string;
  storeKind: string;
  storePath: string;
  calendarType: string; // "calendar" | "task" | "both"
  isVisibleInThunderbird: boolean;
  eventCount: number;
  taskCount: number;
  defaultCalendarFolderPath: string[];
  defaultTaskFolderPath: string[];
  accountId: string | null;
}

export interface DiscoveredAddressBook {
  displayName: string;
  path: string;
  format: string; // "thunderbird-sqlite" | "thunderbird-mab"
  defaultFolderPath?: string[];
  contactCount: number | null; // null = unknown
  accountId: string | null;
}

export interface DiscoverResult {
  root: string;
  layout: string;
  sources: DiscoveredSource[];
  warnings: DiscoverWarning[];
  skipped: DiscoverSkipped[];
  pairing: DiscoverPairing;
  accounts: Account[];
  accountNotes?: AccountNote[];
  /** Profiles below the chosen folder, when it is not clear which one is meant. */
  profiles?: string[];
  calendars: DiscoveredCalendar[];
  addressBooks: DiscoveredAddressBook[];
  schemaVersion?: number;
}

/** A discovery source merged with its scan counts. `id` is the source `path`
 * (profile-mode identity); `displayName` is the joined nested target path. */
export interface ProfileSourceRow extends SourceRow {
  targetFolderPath: string[];
  msfPath: string | null;
  accountId: string | null;
}

export interface ProfileEntry { name: string; path: string; isDefault: boolean; accounts: string[]; convertible: boolean; mailBytes?: number | null; mailElsewhere?: boolean; lastUsed?: number | null }

export type OutputTarget = { kind: "pstFile"; path: string } | { kind: "folder"; dir: string };
