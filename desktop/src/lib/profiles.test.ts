import { describe, it, expect } from "vitest";
import { visibleProfiles, hiddenProfiles, hiddenNote, profileAccountLabels, profileFacts, profileSubtext, sharedAddressNote, pickDefaultProfile } from "./profiles";
import type { ProfileEntry } from "./types";

const p = (o: Partial<ProfileEntry>): ProfileEntry =>
  ({ name: "default", path: "/p/default", isDefault: false, accounts: [], convertible: true, ...o });

describe("labels", () => {
  it("one account -> single label", () =>
    expect(profileAccountLabels(p({ accounts: ["a@example.com"] }))).toEqual(["a@example.com"]));
  it("multiple accounts -> one label each, no collapsing", () =>
    expect(profileAccountLabels(p({ accounts: ["a@example.com", "b@example.com"] }))).toEqual(["a@example.com", "b@example.com"]));
  it("falls back to raw name when no accounts resolved", () =>
    expect(profileAccountLabels(p({ name: "work", accounts: [] }))).toEqual(["work"]));
  it("subtext is name · path", () => expect(profileSubtext(p({ name: "work", path: "/p/w" }))).toBe("work · /p/w"));
});

describe("filter + note", () => {
  const list = [p({ name: "a", path: "/a", accounts: ["a@example.com"], convertible: true }),
                p({ name: "default-esr", path: "/esr", convertible: false })];
  it("visible = convertible only", () => expect(visibleProfiles(list).map((x) => x.name)).toEqual(["a"]));
  it("hidden = non-convertible", () => expect(hiddenProfiles(list).map((x) => x.name)).toEqual(["default-esr"]));
  it("note (singular) uses raw name, no path", () => expect(hiddenNote(list)).toBe("“default-esr” was hidden — no convertible mail found in it."));
  it("note null when none hidden", () => expect(hiddenNote([list[0]])).toBeNull());
  it("note (plural)", () => expect(hiddenNote([p({ name: "x", convertible: false }), p({ name: "y", convertible: false })]))
    .toBe("2 profiles were hidden — no convertible mail found."));
});

describe("pickDefaultProfile", () => {
  it("returns null (no change) when a profile is already selected", () =>
    expect(pickDefaultProfile([p({ path: "/a", convertible: true })], "/already")).toBeNull());
  it("single convertible -> its path", () =>
    expect(pickDefaultProfile([p({ path: "/a", convertible: true })], null)).toBe("/a"));
  it("the isDefault convertible wins", () =>
    expect(pickDefaultProfile([p({ path: "/a", convertible: true }), p({ path: "/b", isDefault: true, convertible: true })], null)).toBe("/b"));
  it("does not pick a default when another profile has more mail and was used later", () => {
    const old = p({ path: "/old", isDefault: true, mailBytes: 0, lastUsed: 1000 });
    expect(pickDefaultProfile([old, p({ path: "/new", mailBytes: 5000, lastUsed: 2000 })], null)).toBeNull();
    expect(pickDefaultProfile([{ ...old, mailElsewhere: true }, p({ path: "/new", mailBytes: 5000, lastUsed: 2000 })], null)).toBe("/old");
    expect(pickDefaultProfile([old, p({ path: "/copy", mailBytes: 5000, lastUsed: 500 })], null)).toBe("/old");
  });
  it("takes the profile in use when an old copy of the same account is a default too", () => {
    const partial = p({ path: "/exe", isDefault: true, accounts: ["a@b.c"], mailBytes: 900, lastUsed: 1000 }), full = p({ path: "/store", isDefault: true, accounts: ["A@b.c"], mailBytes: 5000, lastUsed: 2000 });
    expect(pickDefaultProfile([partial, full], null)).toBe("/store");
    expect(pickDefaultProfile([partial, { ...full, lastUsed: 500 }], null)).toBeNull();      // more mail, but older: not clear
    expect(sharedAddressNote([partial, full])).toContain("no mail is doubled");
    expect(sharedAddressNote([partial, { ...full, accounts: ["x@b.c"] }])).toBeNull();
  });
  it("tells an old profile from the one in use", () => {
    expect(profileFacts(p({ mailBytes: 0 }))).toBe("No mail in this folder");
    expect(profileFacts(p({ mailBytes: 5000, lastUsed: Date.UTC(2026, 11, 28, 12) }))).toMatch(/of mail · last used .*2026/);
    expect(profileFacts(p({}))).toBe("");
    // The size cannot count what lies in another place, so it must not look like an unused profile.
    expect(profileFacts(p({ mailBytes: 0, mailElsewhere: true }))).toBe("Mail is in another folder");
    expect(profileFacts(p({ mailBytes: 5000, mailElsewhere: true }))).toMatch(/of mail, and more in another folder$/);
    expect(profileFacts(p({ path: "C:\\Users\\a\\AppData\\Local\\Packages\\MozillaThunderbird.MozillaThunderbirdRelease_h5892qc0xkpca\\LocalCache\\Roaming\\Thunderbird\\Profiles\\x", mailBytes: 0 }))).toBe("Microsoft Store version · No mail in this folder");
  });
  it("never picks a non-convertible default", () =>
    expect(pickDefaultProfile([p({ path: "/esr", isDefault: true, convertible: false }), p({ path: "/a", convertible: true })], null)).toBe("/a"));
});

it("chooses none when two installations of Thunderbird have different profiles", () => {
  const entry = (name: string) => ({ name, path: name, isDefault: true, accounts: [], convertible: true });
  expect(pickDefaultProfile([entry("a"), entry("b")], null)).toBeNull();
});
