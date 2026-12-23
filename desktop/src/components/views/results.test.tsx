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
      const page = html(<View state={state} onConvertAnother={none} />);
      expect(page).toContain(partial);
      expect(page).toContain("Old.partial-1");
    }
  });
});
