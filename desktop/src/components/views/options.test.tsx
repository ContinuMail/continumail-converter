// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it } from "vitest";
import { defaultOptions } from "@/lib/options";
import type { ScanResult } from "@/lib/parse";
import { OptionsView } from "./OptionsView";
import { ProfileOptionsView } from "./ProfileOptionsView";
import { ContactNotesOption, EmptyFoldersOption, FollowUpOption } from "./PstExportView";

const none = () => {};
const views: [string, (dropExpunged: boolean) => string][] = [
  ["files", (dropExpunged) => renderToStaticMarkup(
    <OptionsView scan={{ sources: [] } as unknown as ScanResult} previewSources={[]} outputPath={"D:\\out\\Mail.pst"} checkedIds={new Set()} skipEmpty={false}
      options={{ ...defaultOptions(), dropExpunged }} onSetOptions={none} onSetRename={none} onStart={none} onBack={none} />)],
  ["profile", (dropExpunged) => renderToStaticMarkup(
    <ProfileOptionsView rows={[]} outputTarget={null} onOutputTargetChange={none} profileRoot="" checkedIds={new Set()} skipEmpty={false}
      options={{ ...defaultOptions(), dropExpunged }} onSetOptions={none} onStart={none} onBack={none} calendars={[]} addressBooks={[]} />)],
];

describe.each(views)("deleted mail in the options for %s", (_, page) => {
  const beside = (html: string) => html.slice(html.indexOf('data-note="deleted-mail"'), html.indexOf("Start conversion"));

  it("says before the start that deleted mail is included, and offers to leave it out", () => {
    const html = page(false).replace(/&#x27;/g, "'");
    expect(html).toContain("stays in the mail file until its folder is compacted");
    expect(html).toMatch(/name="deleted"[^>]*checked=""[^>]*\/>Include it \(default\)/);
    expect(html).toContain("Leave it out");
    expect(beside(html)).toContain("Deleted mail that is still in the files will be included.");
  });

  it("says before the start that deleted mail is left out", () => {
    const html = page(true);
    expect(html).toMatch(/name="deleted"[^>]*checked=""[^>]*\/>Leave it out/);
    expect(beside(html)).toContain("Deleted mail will be left out.");
  });
});

describe.each(views)("reminders and tasks in the options for %s", (_, page) => {
  it("says before the start that they show in Outlook, and that overdue ones can ring at once", () => {
    const html = page(false);
    expect(html).toMatch(/type="checkbox"[^>]*checked=""[^>]*\/>\s*<span>Show reminders and tasks in Outlook/);
    expect(html).toContain("Overdue reminders can ring at once");
  });
});

describe.each(views)("the list of tags in the options for %s", (_, page) => {
  it("is not shared unless the user asks for it, and says who can read it", () => {
    const html = page(false);
    expect(html).toMatch(/<input type="checkbox" class="mt-1"\/>\s*<span>List all tags in every PST/);
    expect(html).toContain("Everyone who gets the PST can read their names");
  });
});

describe.each(views)("detached files in the options for %s", (_, page) => {
  it("says that only the chosen folder is read, and nothing is downloaded", () => {
    const html = page(false);
    expect(html).toContain("Only files in this folder are read, as they are now, and nothing is downloaded.");
    expect(html).not.toContain("Do not use a folder with detached attachments");
  });
});

describe.each(views)("what each choice costs, in the options for %s", (_, page) => {
  it.each([
    "Outlook then does not show which folder a mail came from",
    "In Outlook it looks like any other mail",
    "The PST becomes somewhat larger",
  ])("%s", (text) => expect(page(false)).toContain(text));
});

describe("choices that only a profile has", () => {
  it.each([
    "What you clear here is not in the PST",
    "takes it out of the folder it is in",
    "Outlook gets a search folder where it finds the same mail",
  ])("%s", (text) => expect(views[1][1](false)).toContain(text));
});

describe("choices of the export", () => {
  it("says what happens without the file of follow-up tasks", () => {
    const html = renderToStaticMarkup(<FollowUpOption checked onChange={none} />);
    expect(html).toContain("If the PST has such dates and you leave out the file, they are not exported and the result is held back as not complete.");
  });
  it("says what goes into the notes of contacts, and what a change there does", () => {
    const html = renderToStaticMarkup(<ContactNotesOption checked onChange={none} />);
    expect(html).toMatch(/checked=""/);
    expect(html).toContain("takes unchanged lines out again");
    expect(html).toContain("If you change or delete a line, Outlook does not get the old value back.");
  });
  it("says what else can be empty", () => {
    const html = renderToStaticMarkup(<EmptyFoldersOption checked onChange={none} />);
    expect(html).toMatch(/checked=""/);
    expect(html).toContain("address books and calendars");
  });
});

describe.each(views)("the original form of the mail in the options for %s", (_, page) => {
  it("says before the start that it is in the PST, and what that means when the PST is given away", () => {
    const html = page(false);
    expect(html).toMatch(/type="checkbox"[^>]*checked=""[^>]*\/>\s*<span>Keep the original form of each mail/);
    expect(html).toContain("also after you edit the mail in Outlook");
    expect(html).toContain("clean copy");
  });
});

describe("calendars that are only online", () => {
  const page = (online?: string[]) => renderToStaticMarkup(
    <ProfileOptionsView rows={[]} outputTarget={null} onOutputTargetChange={none} profileRoot="" checkedIds={new Set()} skipEmpty={false}
      options={defaultOptions()} onSetOptions={none} onStart={none} onBack={none} calendars={[]} addressBooks={[]} online={online} />);
  it("are named before the start, with the way to include them", () => {
    expect(page(["Work", "Holidays"])).toContain("not converted: Work, Holidays.");
    expect(page(["Work"])).toContain("Offline Support");
    expect(page()).not.toContain("Offline Support");
  });
});
