// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

interface DeletedMailOptionProps {
  dropExpunged: boolean;
  onChange: (dropExpunged: boolean) => void;
}

/** The choice between including and leaving out mail that was deleted but is still in the file. */
export function DeletedMailOption({ dropExpunged, onChange }: DeletedMailOptionProps) {
  return (
    <div>
      <div className="mb-1 text-sm font-medium text-foreground">Deleted mail</div>
      <label className="flex items-center gap-2 text-sm text-foreground">
        <input type="radio" name="deleted" checked={!dropExpunged} onChange={() => onChange(false)} />
        Include it (default)
      </label>
      <label className="mt-1 flex items-center gap-2 text-sm text-foreground">
        <input type="radio" name="deleted" checked={dropExpunged} onChange={() => onChange(true)} />
        Leave it out
      </label>
      <p className="mt-1 text-xs text-light-gray">
        Deleted mail stays in the mail file until its folder is compacted. In Outlook it looks like any other mail.
        Mail in Trash is not affected.
      </p>
    </div>
  );
}

/** Stands beside the start button, so that nobody starts without knowing. */
export function DeletedMailNote({ dropExpunged }: { dropExpunged: boolean }) {
  return (
    <p data-note="deleted-mail" className="text-xs text-muted-foreground">
      {dropExpunged ? "Deleted mail will be left out." : "Deleted mail that is still in the files will be included."}
    </p>
  );
}
