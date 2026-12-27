// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { describeIssue, type IssueCount } from "@/lib/outcome";

const ORIGINS: [string, string][] = [
  ["source", "Could not be read in the source"],
  ["unavailable", "Not on this computer"],
  ["unsupported", "No place in Thunderbird"],
  ["converter", "Not converted correctly"],
  ["destination", "Known limitations"],
  ["notice", "Good to know"],
];

/** Counts per issue, grouped by who caused them. */
export function IssueList({ issues }: { issues: IssueCount[] }) {
  if (issues.length === 0) return null;
  const known = ORIGINS.map(([origin]) => origin);
  const groups = [...ORIGINS, ["", "Other"] as const].map(([origin, title]) => ({
    title,
    rows: issues.filter((i) => (origin ? i.origin === origin : !known.includes(i.origin))).sort((a, b) => b.count - a.count),
  }));
  return (
    <div className="mt-4 max-h-64 shrink-0 overflow-auto rounded-[10px] border border-border bg-card text-sm">
      {groups.filter((g) => g.rows.length > 0).map((g) => (
        <section key={g.title}>
          <h2 className="border-b border-border bg-muted px-3.5 py-1.5 text-xs font-semibold text-foreground">{g.title}</h2>
          <ul>
            {g.rows.map((i) => (
              <li key={i.code} className="flex gap-3 px-3.5 py-1.5 text-foreground" title={i.code}>
                <span className="mr-auto">{describeIssue(i.code, i.origin)}</span>
                <span className="tabular-nums">{i.count.toLocaleString()}</span>
              </li>
            ))}
          </ul>
        </section>
      ))}
    </div>
  );
}

export function FolderList({ title, folders }: { title: string; folders: string[] }) {
  if (folders.length === 0) return null;
  return (
    <div className="mt-4 text-sm text-muted-foreground">
      <p>{title}</p>
      <ul>
        {folders.map((f) => <li key={f} className="break-all text-foreground">{f}</li>)}
      </ul>
    </div>
  );
}

export function Leftovers({ folders }: { folders: string[] }) {
  return <FolderList title="An earlier run left unfinished files here. They were not changed:" folders={folders} />;
}
