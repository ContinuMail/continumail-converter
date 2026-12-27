// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import { X } from "lucide-react";
import { Button } from "@/components/ui/button";
import { pickOutputFolder } from "@/lib/engine";

interface DetachedFilesOptionProps {
  folder: string | null;
  onChange: (folder: string | null) => void;
}

/** Nothing outside the mail is read unless the user names a folder here. */
export function DetachedFilesOption({ folder, onChange }: DetachedFilesOptionProps) {
  async function choose() {
    const chosen = await pickOutputFolder();
    if (chosen) onChange(chosen);
  }
  return (
    <div>
      <div className="mb-1 text-sm font-medium text-foreground">Detached attachments (optional)</div>
      <div className="flex items-center gap-2">
        <Button variant="outline" size="sm" onClick={() => void choose()}>Choose folder…</Button>
        {folder && (
          <Button variant="ghost" size="sm" aria-label="Do not use a folder with detached attachments" onClick={() => onChange(null)}>
            <X className="h-4 w-4" />
          </Button>
        )}
      </div>
      {folder && <div className="mt-1 truncate text-xs text-foreground" title={folder}>{folder}</div>}
      <p className="mt-1 text-xs text-light-gray">
        If you saved attachments outside your mail with Detach, choose the folder they are in to put them back.
        Only files in this folder are read, as they are now, and nothing is downloaded.
      </p>
    </div>
  );
}
