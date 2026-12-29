// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { emptyOutcome } from "@/lib/outcome";
import { initialConvertState } from "@/lib/useConvert";
import { CancelledView } from "./CancelledView";
import { DoneView } from "./DoneView";
import { ErrorView } from "./ErrorView";
import { IncompleteView } from "./IncompleteView";

const partial = "D:\\out\\Mail.partial-0123456789abcdef0123456789abcdef";
const none = () => {};
const html = (view: ReactNode) => renderToStaticMarkup(view).replace(/&#x27;/g, "'");
const base = {
  ...emptyOutcome, outcome: "incomplete", partials: [partial], leftovers: ["D:\\out\\Old.partial-1"], report: "D:\\out\\conversion-report.json",
  issues: [{ code: "address-changed", origin: "converter", count: 1234 }, { code: "message-unreadable", origin: "source", count: 2 }],
};
const incomplete = (result: object) =>
  html(<IncompleteView result={{ ...base, ...result }} onAccepted={none} onTryAgain={none} onConvertAnother={none} />);

describe("result screens", () => {
  it("shows a damaged source with the choice to keep the result", () => {
    const page = incomplete({ outcome: "source-damaged", canAccept: true });
    expect(page).toContain("Some items in the source could not be read");
    expect(page).toContain("Everything readable was converted. Review what is missing before you use the result.");
    for (const text of ["Keep partial conversion", "Show report", "Try again", partial, "Old.partial-1", "Message could not be read"])
      expect(page).toContain(text);
  });

  it("says what keeping a partial result means, only while it can be kept", () => {
    const text = "Keeping it saves the result with “(partial)” in its name. It still counts as not complete.";
    expect(incomplete({ outcome: "source-damaged", canAccept: true })).toContain(text);
    expect(incomplete({})).not.toContain(text);
    expect(incomplete({ outcome: "source-damaged", canAccept: true, partials: [], accepted: ["D:\\out\\Mail (partial).pst"] })).not.toContain(text);
  });

  it("still says partial after accepting", () => {
    const page = incomplete({ outcome: "source-damaged", canAccept: true, partials: [], accepted: ["D:\\out\\Mail (partial).pst"] });
    expect(page).toContain("Partial conversion");
    expect(page).toContain("Some items in the source could not be read");
    expect(page).toContain("Message could not be read");
    expect(page).toContain("Mail (partial).pst");
    expect(page).not.toContain("Keep partial conversion");
    expect(page).not.toContain(partial);
  });

  it("shows an incomplete conversion without that choice", () => {
    const page = incomplete({});
    expect(page).toContain("The conversion is not complete");
    expect(page).toContain("Some information could not be converted correctly. The result was kept in a separate folder. Keep your original mailbox.");
    for (const text of ["Show report", "Try again", partial, (1234).toLocaleString()]) expect(page).toContain(text);
    expect(page).not.toContain("Keep partial conversion");
  });

  const missing = {
    canAccept: true, acceptable: [partial], conversionErrors: 0, unavailable: { messages: 37, foldersUnknown: 0, accountsUnknown: 0 },
    issues: [{ code: "mail-not-on-this-computer", origin: "unavailable", count: 37 }],
  };
  const partly = (result: object) =>
    html(<IncompleteView result={{ ...base, ...missing, ...result }} converted={99963} onAccepted={none} onTryAgain={none} onConvertAnother={none} />);

  it("says how much was converted when Thunderbird did not download all mail", () => {
    const page = partly({});
    expect(page).toContain("Conversion partially completed");
    expect(page).toMatch(new RegExp(`${(99963).toLocaleString()}</dt><dd[^>]*>messages converted`));
    expect(page).toMatch(/37<\/dt><dd[^>]*>messages unavailable locally/);
    expect(page).toMatch(/0<\/dt><dd[^>]*>conversion errors/);
    for (const text of ["Some messages have not been downloaded by Thunderbird", "Synchronization &amp; Storage", "Download/Sync Now", "View details", "Keep partial conversion", "Not on this computer"])
      expect(page).toContain(text);
    expect(page).toMatch(/<div[^>]*hidden=""[^>]*>.*Not on this computer/);
    expect(page).not.toContain("Conversion complete");
  });

  it("says that the content of a folder is unknown, and gives no number for it", () => {
    const page = partly({ unavailable: { messages: 0, foldersUnknown: 1, accountsUnknown: 2 } });
    expect(page).not.toContain("unavailable locally");
    expect(page).toMatch(/1<\/dt><dd[^>]*>folder of a mail server with an unknown amount of mail/);
    expect(page).toMatch(/2<\/dt><dd[^>]*>accounts without mail on this computer. How much mail they have is unknown/);
  });

  it("still says partial after the user kept it", () => {
    const page = partly({ partials: [], acceptable: [], accepted: ["D:\\out\\Mail (partial).pst"] });
    for (const text of ["Conversion partially completed", "messages unavailable locally", "Mail (partial).pst"]) expect(page).toContain(text);
    expect(page).not.toContain("Keep partial conversion");
  });

  it("asks before it keeps a result that misses mail of a local folder", () => {
    const lost = { messages: 0, foldersUnknown: 0, accountsUnknown: 0, lostLocally: 5 };
    const page = partly({ unavailable: lost });
    expect(page).toMatch(/5<\/dt><dd[^>]*>messages missing from local folders/);
    for (const text of ["cannot be downloaded again", "backup", "Do you want to keep the result without them?", "Leave it withheld", "Continue without them"]) expect(page).toContain(text);
    expect(page).not.toContain("Keep partial conversion");
    expect(page).not.toContain("Download/Sync Now");      // that would not help
    const both = partly({ unavailable: { ...lost, messages: 37 } });
    for (const text of ["Download/Sync Now", "Continue without them"]) expect(both).toContain(text);
    expect(partly({})).not.toContain("Leave it withheld");
    const kept = partly({ unavailable: lost, partials: [], acceptable: [], accepted: ["D:\\out\\Mail (partial).pst"] });
    expect(kept).toContain("messages missing from local folders");
    expect(kept).not.toContain("Continue without them");
  });

  it("lets the user keep an export in which only notes of Outlook are missing", () => {
    const notes = (count: number) => ({ unavailable: null, conversionErrors: null, issues: [{ code: "notes-left-out", origin: "unsupported", count }, { code: "message-unreadable", origin: "source", count: 1 }] });
    const page = partly(notes(3));
    for (const text of ["Conversion partially completed", "3 notes or journal entries were left out", "Keep your PST", "No place in Thunderbird", "Keep partial conversion", "Message could not be read"]) expect(page).toContain(text);
    expect(page).not.toContain('hidden=""');              // the damaged mail is in sight
    expect(page).not.toContain("Download/Sync Now");
    expect(partly(notes(1))).toContain("One note or journal entry was left out");
    const held = partly({ ...notes(3), acceptable: [] });
    expect(held).toContain("The conversion is not complete");
    expect(held).not.toContain("Keep partial conversion");
  });

  it("lets the user keep a result in which one small detail is missing", () => {
    const small = { unavailable: null, conversionErrors: 1, issues: [{ code: "original-not-kept", origin: "converter", count: 1 }] };
    const page = partly(small);
    for (const text of ["Conversion partially completed", "Mail whose original bytes could not be kept", "Keep partial conversion"]) expect(page).toContain(text);
    expect(page).not.toContain("could not be converted correctly");
    expect(partly({ ...small, acceptable: [] })).not.toContain("Keep partial conversion");
  });

  it("names a result that cannot be kept beside one that can", () => {
    const page = partly({ partials: [partial, "D:\\out\\Bad.partial-1"], conversionErrors: 2 });
    expect(page).toMatch(/2<\/dt><dd[^>]*>conversion errors/);
    expect(page.indexOf("cannot be kept")).toBeGreaterThan(0);
    expect(page.indexOf("Bad.partial-1")).toBeGreaterThan(page.indexOf("cannot be kept"));
  });

  it("explains missing mail also when the result cannot be kept", () => {
    const page = partly({ canAccept: false, acceptable: [], conversionErrors: 3 });
    expect(page).toContain("The conversion is not complete");
    expect(page).toContain("Download/Sync Now");
    expect(page).not.toContain("Keep partial conversion");
  });

  it("does not claim that a separate folder exists when there is none", () => {
    expect(incomplete({ partials: [] })).not.toContain("separate folder");
  });

  it("lists known limitations above the output", () => {
    const state = {
      ...initialConvertState, phase: "done" as const, outcome: "complete-with-limitations", outputs: ["D:\\out\\Mail.pst"],
      issues: [{ code: "reminder-omitted", origin: "destination", count: 3 }], leftovers: base.leftovers,
    };
    const page = html(<DoneView state={state} onConvertAnother={none} />);
    expect(page).toContain("Converted with known limitations");
    expect(page).not.toContain("Conversion complete");
    expect(page.indexOf("Reminder")).toBeGreaterThan(0);
    expect(page.indexOf("Reminder")).toBeLessThan(page.indexOf("Mail.pst"));
    expect(page).toContain("Old.partial-1");
    expect(html(<DoneView state={{ ...state, outcome: "complete", issues: [] }} onConvertAnother={none} />)).toContain("Conversion complete");
  });

  it("names the folders after a cancel or an error", () => {
    const state = { ...initialConvertState, ...base, errorMessage: "boom" };
    for (const View of [CancelledView, ErrorView]) {
      const page = html(<View state={state} onTryAgain={none} onConvertAnother={none} />);
      expect(page).toContain("Try again");
      expect(page).toContain(partial);
      expect(page).toContain("Old.partial-1");
    }
  });
});
