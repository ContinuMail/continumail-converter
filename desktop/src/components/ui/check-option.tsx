// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
import type { ReactNode } from "react";

interface ChoiceProps {
  checked: boolean;
  onChange: (checked: boolean) => void;
}

/** What a choice does and what it costs, in a sentence or two below it. */
export function ChoiceNote({ children }: { children: ReactNode }) {
  return <p className="mt-1 text-xs text-light-gray">{children}</p>;
}

/** A check box with its short explanation. */
export function CheckOption({ label, checked, onChange, children }: ChoiceProps & { label: string; children: ReactNode }) {
  return (
    <div>
      <label className="flex items-start gap-2 text-sm text-foreground">
        <input type="checkbox" className="mt-1" checked={checked} onChange={(e) => onChange(e.target.checked)} />
        <span>{label}</span>
      </label>
      <ChoiceNote>{children}</ChoiceNote>
    </div>
  );
}

/** Mail files need it too: those of an export of ours get the dates of their flags back. */
export function ToDoBarOption(props: ChoiceProps) {
  return (
    <CheckOption label="Show reminders and tasks in Outlook" {...props}>
      When Outlook opens the PST, its reminders ring, and its tasks and dated flags are in the To-Do List.
      Overdue reminders can ring at once. Without this, they are only in their own folders.
    </CheckOption>
  );
}

export function AllCategoriesOption(props: ChoiceProps) {
  return (
    <CheckOption label="List all tags in every PST" {...props}>
      A PST normally lists only the coloured tags and categories that it uses. With this it lists all of them, also
      unused ones and those of your other accounts. Everyone who gets the PST can read their names.
    </CheckOption>
  );
}

export function FolderMappingNote() {
  return <ChoiceNote>Flatten puts all mail into one folder. Outlook then does not show which folder a mail came from.</ChoiceNote>;
}
