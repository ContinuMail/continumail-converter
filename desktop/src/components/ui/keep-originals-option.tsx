// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

interface KeepOriginalsOptionProps {
  checked: boolean;
  onChange: (checked: boolean) => void;
}

/** The old text stays readable for someone with the right tools, so this is said before the conversion. */
export function KeepOriginalsOption({ checked, onChange }: KeepOriginalsOptionProps) {
  return (
    <div>
      <div className="mb-1 text-sm font-medium text-foreground">Way back to Thunderbird</div>
      <label className="flex items-start gap-2 text-sm text-foreground">
        <input type="checkbox" className="mt-1" checked={checked} onChange={(e) => onChange(e.target.checked)} />
        <span>Keep the original form of each mail (default)</span>
      </label>
      <p className="mt-1 text-xs text-light-gray">
        An unchanged mail can then be exported again exactly as it was. The PST becomes somewhat larger. Outlook does not show
        the original form. It stays in the PST also after you edit the mail in Outlook, so make a clean copy before you give
        the PST to someone else.
      </p>
    </div>
  );
}
